using System.Data.Common;

namespace PitCrewSharp.Services;

/// <summary>
/// Keeps the local telemetry database from growing with every lap ever driven (2.5 GB on the game PC by October 2026,
/// about 14 rows a second with 148 columns). Agreed with the owner on 9 October 2026, the same rule as the server's
/// telemetry_retention.py:
/// <list type="bullet">
/// <item>a session younger than <see cref="KeepDays"/> keeps all of its telemetry;</item>
/// <item>an older one keeps only the telemetry of its fastest valid lap (found with
/// <see cref="LocalTelemetryStore.ResolveTelemetryLap"/>, the rule the personal best, the track map and Jack's history
/// use), or none when it has no valid lap (BeamNG free roam, rally, drift: their results are in their own tables);</item>
/// <item>rows not yet uploaded are never touched: such a session waits until it is synced;</item>
/// <item>sessions, lap times, corner passes and every other table stay; only the corner pictures that builds before
/// 13 September 2026 kept inside corner_passes are emptied. Corner pictures are off since 9 October (never read back), and
/// the JPEG files the later builds wrote go after a day (ScreenshotService.PurgeOlderThan).</item>
/// </list>
/// A trimmed session is marked (sessions.telemetry_trimmed_at), so a later run skips it. Afterwards the file is compacted
/// (VACUUM) when at least a quarter of it is free space.
/// </summary>
public static class TelemetryRetention
{
    public const int KeepDays = 30;
    private const double VacuumFreeShare = 0.25;

    private const string OldPictures = "screenshot_brake IS NOT NULL OR screenshot_turnin IS NOT NULL OR screenshot_throttle IS NOT NULL OR screenshot_exit IS NOT NULL";

    public record Result(int Sessions, long Rows, int KeptLaps, int WaitingForSync, long BytesBefore, long BytesAfter, long PicturePasses);

    /// <summary>One pass over the database file. With <paramref name="apply"/> false nothing changes: the result is what
    /// would go.</summary>
    public static Result Run(string dbPath, bool apply = true, int keepDays = KeepDays, bool vacuum = true,
        Action<string>? log = null, Func<bool>? mayCompact = null)
    {
        long before = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
        int sessions = 0, keptLaps = 0, waiting = 0;
        long rows = 0;
        using var conn = LocalTelemetryDatabase.CreateConnection(dbPath, readOnly: !apply, pooling: false);
        conn.Open();

        bool hasMark = ColumnExists(conn, "sessions", "telemetry_trimmed_at");
        if (apply && !hasMark)
        {
            Execute(conn, "ALTER TABLE sessions ADD COLUMN telemetry_trimmed_at TEXT");
            hasMark = true;
        }

        string cutoff = DateTime.UtcNow.AddDays(-keepDays).ToString("yyyy-MM-ddTHH:mm:ss");
        var candidates = new List<long>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM sessions WHERE COALESCE(started_at, '') < @cutoff"
                + (hasMark ? " AND telemetry_trimmed_at IS NULL" : "") + " ORDER BY id";
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            using var r = cmd.ExecuteReader();
            while (r.Read()) candidates.Add(r.GetInt64(0));
        }

        foreach (var sessionId in candidates)
        {
            if (Scalar(conn, "SELECT COUNT(*) FROM telemetry WHERE session_id = @s AND synced = 0", sessionId) > 0)
            {
                waiting++;
                continue;
            }
            int? keep = KeepLap(conn, sessionId);
            string where = keep is null
                ? "session_id = @s"
                : "session_id = @s AND (lap IS NULL OR lap <> @lap)";
            if (!apply)
            {
                rows += Scalar(conn, $"SELECT COUNT(*) FROM telemetry WHERE {where}", sessionId, keep);
            }
            else
            {
                using var tx = conn.BeginTransaction();
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = $"DELETE FROM telemetry WHERE {where}";
                    del.Parameters.AddWithValue("@s", sessionId);
                    if (keep is not null) del.Parameters.AddWithValue("@lap", keep.Value);
                    rows += del.ExecuteNonQuery();
                }
                using (var mark = conn.CreateCommand())
                {
                    mark.Transaction = tx;
                    mark.CommandText = "UPDATE sessions SET telemetry_trimmed_at = @now WHERE id = @s";
                    mark.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
                    mark.Parameters.AddWithValue("@s", sessionId);
                    mark.ExecuteNonQuery();
                }
                tx.Commit();
            }
            sessions++;
            if (keep is not null) keptLaps++;
        }

        long picturePasses = 0;
        if (ColumnExists(conn, "corner_passes", "screenshot_brake"))
        {
            if (!apply)
                picturePasses = Scalar(conn, $"SELECT COUNT(*) FROM corner_passes WHERE {OldPictures}");
            else
            {
                // A few hundred rows at a time, each its own write: a session being recorded meanwhile waits a moment at most.
                long cleared;
                do
                {
                    using var clear = conn.CreateCommand();
                    clear.CommandText = $@"UPDATE corner_passes SET screenshot_brake = NULL, screenshot_turnin = NULL,
                        screenshot_throttle = NULL, screenshot_exit = NULL
                        WHERE id IN (SELECT id FROM corner_passes WHERE {OldPictures} LIMIT 500)";
                    picturePasses += cleared = clear.ExecuteNonQuery();
                } while (cleared > 0);
            }
        }

        if (apply && vacuum)
        {
            long pages = Scalar(conn, "PRAGMA page_count"), free = Scalar(conn, "PRAGMA freelist_count");
            if (pages > 0 && free >= pages * VacuumFreeShare && mayCompact?.Invoke() == false)
            {
                log?.Invoke("compacting skipped: a game is running");
            }
            else if (pages > 0 && free >= pages * VacuumFreeShare)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    Execute(conn, "VACUUM");
                    // With the write-ahead log (LocalTelemetryStore) the compacted pages sit in the -wal file until a
                    // checkpoint: only then does the database file itself shrink.
                    Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE)");
                    log?.Invoke($"compacted in {watch.Elapsed.TotalSeconds:0} s");
                }
                catch (DbException ex)
                {
                    // Busy (a session started) or too little disk space: the free pages are reused anyway, try next time.
                    log?.Invoke($"compacting skipped: {ex.Message}");
                }
            }
        }
        conn.Close();
        LocalTelemetryDatabase.ClearPool(conn);
        long after = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
        return new Result(sessions, rows, keptLaps, waiting, before, after, picturePasses);
    }

    /// <summary>The telemetry lap of the session's fastest valid lap, or null when it has none.</summary>
    private static int? KeepLap(DbConnection conn, long sessionId)
    {
        int lapNumber;
        double lapTime;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT lap_number, lap_time FROM lap_times
                WHERE session_id = @s AND valid = 1 AND lap_time > 0
                ORDER BY lap_time ASC, lap_number ASC LIMIT 1";
            cmd.Parameters.AddWithValue("@s", sessionId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            lapNumber = r.GetInt32(0);
            lapTime = r.GetDouble(1);
        }
        return LocalTelemetryStore.ResolveTelemetryLap(conn, sessionId, lapNumber, lapTime);
    }

    private static bool ColumnExists(DbConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = @c";
        cmd.Parameters.AddWithValue("@c", column);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private static long Scalar(DbConnection conn, string sql, long? sessionId = null, int? lap = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (sessionId is not null) cmd.Parameters.AddWithValue("@s", sessionId.Value);
        if (lap is not null) cmd.Parameters.AddWithValue("@lap", lap.Value);
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? 0 : Convert.ToInt64(v);
    }

    private static void Execute(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
