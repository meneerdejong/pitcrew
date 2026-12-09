using System.Data.SQLite;
using System.Net;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// A driver deletes one of their sessions (22 November 2026: a player on overtake.gg asked for it). The session goes from
/// this PC and, when it was synced, from the server too (Server session_deletion.py: its telemetry, laps and analysis; the
/// safety rating and XP stay as they are, so a race that cost rating cannot be deleted to get it back).
///
/// The server copy goes first: a session deleted here but left on the server would come back with the next download, so
/// when the server cannot be reached nothing is deleted and the driver is told why. A session deleted on the website stays
/// on this PC; the server refuses to take it again (410) and the sync stops offering it (<see cref="LocalTelemetryStore.ForgetServerCopy"/>).
/// </summary>
public static class SessionDeletion
{
    public enum Outcome { Deleted, Recording, NeedsLogin, ServerFailed, NotFound }

    public sealed record Result(Outcome Outcome, string? Error = null)
    {
        public bool Success => Outcome == Outcome.Deleted;

        /// <summary>The line to show the driver, in the app's language.</summary>
        public string Message => Outcome switch
        {
            Outcome.Deleted => L.Get("ui.session_delete.done"),
            Outcome.Recording => L.Get("ui.session_delete.recording"),
            Outcome.NeedsLogin => L.Get("ui.session_delete.needs_login"),
            Outcome.NotFound => L.Get("ui.session_delete.not_found"),
            _ => L.Get("ui.session_delete.server_failed", Error ?? ""),
        };
    }

    /// <summary>
    /// Delete a session by its id on this PC and/or on the server (0 for "not there"). Either id may be unknown: the other
    /// is looked up. <paramref name="store"/> access goes through <paramref name="useStore"/> (the Linux host locks it).
    /// </summary>
    public static async Task<Result> DeleteAsync(PitCrewApiClient api, Func<Func<LocalTelemetryStore, object?>, object?> useStore,
        int localId, int serverId, CancellationToken token = default)
    {
        if (localId <= 0 && serverId > 0)
            localId = (int)(useStore(s => s.LocalSessionIdForServer(serverId) ?? 0) ?? 0);
        if (serverId <= 0 && localId > 0)
            serverId = (int)(useStore(s => s.GetServerSessionId(localId)) ?? 0);
        if (localId <= 0 && serverId <= 0) return new Result(Outcome.NotFound);
        if (localId > 0 && (bool)(useStore(s => s.CurrentSessionId == localId) ?? false)) return new Result(Outcome.Recording);

        if (serverId > 0)
        {
            if (!api.IsLoggedIn) return new Result(Outcome.NeedsLogin);
            var (status, error) = await api.DeleteSessionAsync(serverId, token);
            token.ThrowIfCancellationRequested();
            // 404: not (or no longer) on the server, which is what was asked
            if (status != HttpStatusCode.OK && status != HttpStatusCode.NotFound)
                return new Result(Outcome.ServerFailed, error ?? ((int)status).ToString());
            if (status == HttpStatusCode.NotFound && localId <= 0) return new Result(Outcome.NotFound);
        }
        if (localId > 0) useStore(s => { s.DeleteSession(localId); return null; });
        return new Result(Outcome.Deleted);
    }
}

public partial class LocalTelemetryStore
{
    /// <summary>
    /// Remove a session and everything recorded with it from this PC: every table with a session_id column (telemetry, lap
    /// times, corner passes, pending uploads, coach notes, AI laps, drift runs...), then the session itself, in one
    /// transaction. The track's corner map and the driver's settings are not the session's and stay.
    /// </summary>
    public void DeleteSession(int localSessionId)
    {
        if (_connection == null || localSessionId <= 0) return;
        if (localSessionId == _currentSessionId) throw new InvalidOperationException("The session being recorded cannot be deleted");
        var tables = new List<string>();
        using (var list = new SQLiteCommand("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> 'sessions'", _connection))
        using (var r = list.ExecuteReader())
            while (r.Read()) tables.Add(r.GetString(0));
        using var transaction = _connection.BeginTransaction();
        foreach (var table in tables)
        {
            bool hasSession = false;
            using (var info = new SQLiteCommand($"PRAGMA table_info(\"{table.Replace("\"", "\"\"")}\")", _connection))
            using (var r = info.ExecuteReader())
                while (r.Read()) hasSession |= string.Equals(r.GetString(1), "session_id", StringComparison.OrdinalIgnoreCase);
            if (!hasSession) continue;
            using var del = new SQLiteCommand($"DELETE FROM \"{table.Replace("\"", "\"\"")}\" WHERE session_id = @id", _connection, transaction);
            del.Parameters.AddWithValue("@id", localSessionId);
            del.ExecuteNonQuery();
        }
        using (var del = new SQLiteCommand("DELETE FROM sessions WHERE id = @id", _connection, transaction))
        {
            del.Parameters.AddWithValue("@id", localSessionId);
            del.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// The driver deleted this session's server copy (on the website): it stays here, and the sync stops trying to upload
    /// it (no server id, marked synced). Its frames stay marked unsynced, so the local trimming never removes them.
    /// </summary>
    public void ForgetServerCopy(int localSessionId)
    {
        if (_connection == null) return;
        using var transaction = _connection.BeginTransaction();
        foreach (var sql in new[]
                 {
                     "UPDATE sessions SET synced = 1, server_id = NULL, upload_completion_pending = 0 WHERE id = @id",
                     "DELETE FROM pending_telemetry_batches WHERE session_id = @id",
                 })
        {
            using var cmd = new SQLiteCommand(sql, _connection, transaction);
            cmd.Parameters.AddWithValue("@id", localSessionId);
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}

public partial class PitCrewApiClient
{
    /// <summary>The error of a session upload the server refuses because the driver deleted that session.</summary>
    public const string SessionDeleted = "SESSION_DELETED";

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _goneSessions = new();

    /// <summary>
    /// The server answered "session not found" for this session while its frames or laps were being uploaded: the driver
    /// deleted it (on the website) halfway through the upload. The sync then keeps it on this PC only
    /// (<see cref="LocalTelemetryStore.ForgetServerCopy"/>) instead of retrying every round.
    /// </summary>
    public bool WasDeletedOnServer(int serverSessionId) => serverSessionId > 0 && _goneSessions.ContainsKey(serverSessionId);

    /// <summary>A 404 with the route's own JSON error is the session gone; a plain 404 page (no route) or any other failure is not.</summary>
    private void NoteGone(HttpStatusCode status, string body, int serverSessionId)
    {
        if (status == HttpStatusCode.NotFound && serverSessionId > 0 && !string.IsNullOrEmpty(SafeDeserialize<ErrorResponse>(body, out _)?.Error))
            _goneSessions[serverSessionId] = 0;
    }

    /// <summary>Delete one of the driver's own sessions on the server: OK, NotFound (not theirs, or already gone), or another status.</summary>
    public async Task<(HttpStatusCode Status, string? Error)> DeleteSessionAsync(int serverSessionId, CancellationToken token = default)
    {
        try
        {
            using var response = await _client.DeleteAsync($"{BaseUrl}/api/sessions/{serverSessionId}", token);
            if (response.IsSuccessStatusCode) return (HttpStatusCode.OK, null);
            var body = await response.Content.ReadAsStringAsync(token);
            var error = SafeDeserialize<ErrorResponse>(body, out _)?.Error;
            // A 404 without the route's JSON is a server without session deletion (before it was deployed): not "already
            // gone", or this PC would drop its copy while the server keeps its own and sends it back with the next download
            if (response.StatusCode == HttpStatusCode.NotFound && string.IsNullOrEmpty(error))
                return (HttpStatusCode.NotImplemented, "server");
            return (response.StatusCode, error);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (HttpStatusCode.ServiceUnavailable, ex.Message);
        }
    }
}
