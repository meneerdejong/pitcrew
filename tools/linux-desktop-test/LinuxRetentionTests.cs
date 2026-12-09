using System.Data.SQLite;
using System.Globalization;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

/// <summary>The housekeeping deletes telemetry, so every rule runs on a synthetic database through the real host.</summary>
internal static class LinuxRetentionTests
{
    private static string Date(int daysAgo) => DateTime.UtcNow.AddDays(-daysAgo).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    private sealed class Db(string path) : IDisposable
    {
        private readonly SQLiteConnection _connection = Open(path);
        private static SQLiteConnection Open(string path) { var c = new SQLiteConnection("Data Source=" + path); c.Open(); return c; }
        public void Sql(string sql) { using var c = _connection.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
        public long Scalar(string sql) { using var c = _connection.CreateCommand(); c.CommandText = sql; return Convert.ToInt64(c.ExecuteScalar()); }
        public long Session(string track, string startedAt, (int Number, float Time, bool Valid)[] laps, int synced, int rowsPerLap = 20)
        {
            Sql($"INSERT INTO sessions(track,track_variation,car,session_type,track_length,started_at,game_name) VALUES ('{track}','','Car','Practice',1000,'{startedAt}','BeamNG.drive')");
            var id = _connection.LastInsertRowId;
            foreach (var lap in laps)
            {
                Sql($"INSERT INTO lap_times(session_id,lap_number,lap_time,valid,timestamp) VALUES({id},{lap.Number},{lap.Time.ToString(CultureInfo.InvariantCulture)},{(lap.Valid ? 1 : 0)},'2026-01-01')");
                using var tx = _connection.BeginTransaction();
                for (var i = 0; i < rowsPerLap; i++)
                    Sql($"INSERT INTO telemetry(session_id,timestamp,lap,lap_distance,lap_time,speed,synced) VALUES({id},'2026-01-01',{lap.Number - 1},{i * 1000f / rowsPerLap},{(lap.Time * i / (rowsPerLap - 1)).ToString(CultureInfo.InvariantCulture)},40,{synced})");
                tx.Commit();
            }
            return id;
        }
        public long Rows(long session) => Scalar($"SELECT COUNT(*) FROM telemetry WHERE session_id={session}");
        public long Rows(long session, int lap) => Scalar($"SELECT COUNT(*) FROM telemetry WHERE session_id={session} AND lap={lap}");
        public long Trimmed(long session) => Scalar($"SELECT COUNT(*) FROM sessions WHERE id={session} AND telemetry_trimmed_at IS NOT NULL");
        public void Dispose() => _connection.Dispose();
    }

    private static string Prepare(string root, Action<Db> fill)
    {
        var folder = Path.Combine(root, "Anonymous");
        using (var store = new LocalTelemetryStore()) { if (!store.Initialize(folder)) throw new InvalidOperationException(store.LastInitError); }
        LocalTelemetryStore.ReleaseFileHandles();
        var path = Path.Combine(folder, "telemetry.db");
        using var db = new Db(path); fill(db);
        return path;
    }

    private static async Task<List<string>> RunHost(string root, Func<LinuxDesktopHost, Task>? during = null, TimeSpan? delay = null)
    {
        var log = new List<string>();
        await using var host = new LinuxDesktopHost(root, offline: true, retentionDelay: delay ?? TimeSpan.Zero);
        host.Diagnostic += message => { lock (log) log.Add(message); };
        if (during != null) await during(host);
        await host.RetentionFinished.WaitAsync(TimeSpan.FromSeconds(30));
        return log;
    }

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var root = Path.Combine(fixture, "retention");
        (int, float, bool)[] threeLaps = [(1, 62, true), (2, 60, true), (3, 61, true)];
        long fastest = 0, noValid = 0, unsynced = 0, recent = 0, blankDate = 0, future = 0, marked = 0, justOld = 0, justYoung = 0;
        var path = Prepare(root, db =>
        {
            fastest = db.Session("Fastest", Date(60), threeLaps, synced: 1, rowsPerLap: 3000);
            noValid = db.Session("NoValid", Date(60), [(2, 60, false)], synced: 1);
            unsynced = db.Session("Unsynced", Date(60), threeLaps, synced: 0);
            recent = db.Session("Recent", Date(5), threeLaps, synced: 1);
            blankDate = db.Session("BlankDate", "", threeLaps, synced: 1);
            future = db.Session("Future", Date(-400), threeLaps, synced: 1);
            marked = db.Session("Marked", Date(60), threeLaps, synced: 1);
            if (db.Scalar("SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name='telemetry_trimmed_at'") == 0) db.Sql("ALTER TABLE sessions ADD COLUMN telemetry_trimmed_at TEXT");
            db.Sql($"UPDATE sessions SET telemetry_trimmed_at='2026-01-01' WHERE id={marked}");
            justOld = db.Session("JustOld", Date(TelemetryRetention.KeepDays + 1), threeLaps, synced: 1);
            justYoung = db.Session("JustYoung", Date(TelemetryRetention.KeepDays - 1), threeLaps, synced: 1);
        });
        long sessionsBefore, lapsBefore, sizeBefore = new FileInfo(path).Length;
        using (var db = new Db(path)) { sessionsBefore = db.Scalar("SELECT COUNT(*) FROM sessions"); lapsBefore = db.Scalar("SELECT COUNT(*) FROM lap_times"); }
        check("Retention keeps its 30 day term", TelemetryRetention.KeepDays == 30, null);

        var first = await RunHost(root);
        check("Retention ran without an error", !first.Any(l => l.Contains("Error", StringComparison.Ordinal)), string.Join(" | ", first));
        using (var db = new Db(path))
        {
            check("An old session keeps only its fastest lap", db.Rows(fastest, 1) == 3000 && db.Rows(fastest) == 3000 && db.Trimmed(fastest) == 1, $"{db.Rows(fastest)}");
            check("An old session without a valid lap loses its telemetry only", db.Rows(noValid) == 0 && db.Trimmed(noValid) == 1 && db.Scalar($"SELECT COUNT(*) FROM lap_times WHERE session_id={noValid}") == 1, null);
            check("A session not yet uploaded is never touched", db.Rows(unsynced) == 60 && db.Trimmed(unsynced) == 0, $"{db.Rows(unsynced)}");
            check("A session younger than the term keeps everything", db.Rows(recent) == 60 && db.Trimmed(recent) == 0 && db.Rows(justYoung) == 60 && db.Trimmed(justYoung) == 0, null);
            check("A session just past the term is trimmed", db.Rows(justOld) == 20 && db.Trimmed(justOld) == 1, $"{db.Rows(justOld)}");
            check("A session dated in the future keeps everything", db.Rows(future) == 60 && db.Trimmed(future) == 0, null);
            check("A session with a blank date counts as old, as on Windows", db.Rows(blankDate) == 20, $"{db.Rows(blankDate)}");
            check("A session marked before is left alone", db.Rows(marked) == 60, $"{db.Rows(marked)}");
            check("Sessions and lap times all stay", db.Scalar("SELECT COUNT(*) FROM sessions") == sessionsBefore && db.Scalar("SELECT COUNT(*) FROM lap_times") == lapsBefore, null);
            check("The freed space is given back", new FileInfo(path).Length < sizeBefore / 2, $"{sizeBefore} -> {new FileInfo(path).Length}");
            var rated = db.Scalar("SELECT COUNT(DISTINCT session_id) FROM local_rating_history");
            check("The ratings catch up on every session with a valid lap", rated == sessionsBefore - 1, $"{rated} of {sessionsBefore - 1}");
            check("The catch-up remembers how far it came", db.Scalar("SELECT COUNT(*) FROM coach_settings WHERE setting_key='local_ratings_checked_upto'") == 1, null);
        }

        long rowsAfterFirst, historyAfterFirst;
        using (var db = new Db(path)) { rowsAfterFirst = db.Scalar("SELECT COUNT(*) FROM telemetry"); historyAfterFirst = db.Scalar("SELECT COUNT(*) FROM local_rating_history"); }
        await RunHost(root);
        using (var db = new Db(path))
            check("A second run changes nothing and counts no rating twice", db.Scalar("SELECT COUNT(*) FROM telemetry") == rowsAfterFirst && db.Scalar("SELECT COUNT(*) FROM local_rating_history") == historyAfterFirst, null);

        var emptyRoot = Path.Combine(fixture, "retention-empty");
        Prepare(emptyRoot, _ => { });
        var empty = await RunHost(emptyRoot);
        check("An empty database passes through without an error", !empty.Any(l => l.Contains("Error", StringComparison.Ordinal)), string.Join(" | ", empty));

        var corrupt = Path.Combine(fixture, "retention-corrupt.db");
        var garbage = new byte[8192]; new Random(3).NextBytes(garbage); File.WriteAllBytes(corrupt, garbage);
        var refused = false;
        try { TelemetryRetention.Run(corrupt, apply: true); } catch (Exception error) when (error is System.Data.Common.DbException or InvalidOperationException) { refused = true; }
        check("A damaged database is refused and stays as it was", refused && File.ReadAllBytes(corrupt).SequenceEqual(garbage), null);
        var missing = false;
        try { TelemetryRetention.Run(Path.Combine(fixture, "retention-missing.db"), apply: true); } catch (Exception error) when (error is System.Data.Common.DbException or IOException) { missing = true; }
        check("A missing database is refused, not created", missing && !File.Exists(Path.Combine(fixture, "retention-missing.db")), null);

        var otherRoot = Path.Combine(fixture, "retention-other");
        long otherOld = 0;
        var otherPath = Prepare(otherRoot, db => otherOld = db.Session("OtherProfile", Date(60), threeLaps, synced: 1));
        var thirdRoot = Path.Combine(fixture, "retention-third");
        Prepare(thirdRoot, db => db.Session("Third", Date(60), threeLaps, synced: 1));
        await RunHost(thirdRoot);
        using (var db = new Db(otherPath))
            check("Another profile's database is not touched", db.Rows(otherOld) == 60 && db.Scalar("SELECT COUNT(*) FROM local_rating_history") == 0, null);

        var liveRoot = Path.Combine(fixture, "retention-live");
        long liveOld = 0;
        var livePath = Prepare(liveRoot, db => liveOld = db.Session("Busy", Date(60), threeLaps, synced: 1, rowsPerLap: 3000));
        var liveSize = new FileInfo(livePath).Length;
        var recording = 0;
        await RunHost(liveRoot, async host =>
        {
            host.UpdateSettings(s => s.VoicesEnabled = false);
            host.ProcessFrame(new TelemetryData
            {
                Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying, SessionState = SessionState.Practice, RaceState = RaceState.Racing,
                TrackName = "Live", CarName = "Car", TrackLength = 1000, Speed = 40,
            });
            recording = host.CurrentSessionId;
            await host.RetentionFinished.WaitAsync(TimeSpan.FromSeconds(30));
        }, TimeSpan.FromMilliseconds(400));
        using (var db = new Db(livePath))
        {
            check("While a session records the trim still runs", db.Rows(liveOld) == 3000, $"{db.Rows(liveOld)}");
            check("While a session records the file is not compacted", recording > 0 && new FileInfo(livePath).Length >= liveSize, $"session {recording}, {liveSize} -> {new FileInfo(livePath).Length}");
            check("The ratings catch-up stops at the session being recorded", db.Scalar($"SELECT COUNT(*) FROM local_rating_history WHERE session_id={recording}") == 0, null);
        }
    }
}
