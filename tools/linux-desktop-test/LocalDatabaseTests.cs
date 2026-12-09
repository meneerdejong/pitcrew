using System.Diagnostics;
using System.Reflection;
using System.Data.Common;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Replay;

internal static class LocalDatabaseTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var root = Path.Combine(fixture, "wal-reader-lifecycle");
        using var writer = new LocalTelemetryStore();
        check("WAL fixture initializes", writer.Initialize(root), writer.LastInitError);
        var path = writer.GetDatabasePath();
        writer.SaveCoachSetting("durability_fixture", "before-reader-close");
        using (var reader = writer.CreateReadConnection())
        {
            reader.Open();
            check("Independent reader sees the active writer", Read(reader) == "before-reader-close", null);
        }
        // Closing another profile used to clear the Microsoft reader pool while SQLite.Interop
        // still owned the writer. On Unix that could unlink the writer's live WAL/shm files.
        using (var other = new LocalTelemetryStore())
            check("Another profile can open and close beside the writer", other.Initialize(Path.Combine(fixture, "other-wal-profile")), other.LastInitError);
        writer.SaveCoachSetting("durability_fixture", "after-reader-close");
        using (var reader = writer.CreateReadConnection())
        {
            reader.Open();
            check("A fresh reader sees writes after another profile closes", Read(reader) == "after-reader-close", null);
            bool denied = false;
            try { using var change = reader.CreateCommand(); change.CommandText = "DELETE FROM coach_settings"; change.ExecuteNonQuery(); }
            catch (DbException) { denied = true; }
            check("Telemetry readers remain read-only", denied && Read(reader) == "after-reader-close", null);
        }
        var deleted = Directory.EnumerateFiles("/proc/self/fd").Select(p =>
        { try { return new FileInfo(p).LinkTarget ?? ""; } catch (IOException) { return ""; } })
            .Any(p => p.StartsWith(path, StringComparison.Ordinal) && p.EndsWith(" (deleted)", StringComparison.Ordinal));
        check("The active writer has no unlinked database or WAL handles", !deleted, null);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--database-read-child"); start.ArgumentList.Add(path);
        using var child = Process.Start(start)!;
        bool childPassed;
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); childPassed = child.ExitCode == 0; }
        catch (TimeoutException) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); childPassed = false; }
        check("Another process sees the committed write while the writer stays open", childPassed, null);
        using (var secondWriter = LocalTelemetryDatabase.CreateConnection(path, readOnly: false))
        {
            secondWriter.Open(); using var update = secondWriter.CreateCommand();
            update.CommandText = "UPDATE coach_settings SET setting_value='second-writer' WHERE setting_key='durability_fixture'"; update.ExecuteNonQuery();
        }
        check("The primary writer sees a separate rating/retention writer's update", writer.GetCoachSetting("durability_fixture") == "second-writer", null);
        var recording = writer.StartSession("Retention fixture", "Car", "Practice", gameName: "Fixture");
        writer.SaveTelemetry(new TelemetryRecord { Lap = 1, LapTime = 1, Speed = 30, Gear = 3, LapDistance = 100, WorldPosition = [1, 0, 1] });
        writer.SaveTelemetry(new TelemetryRecord { Lap = 1, LapTime = 60, Speed = 30, Gear = 3, LapDistance = 100, WorldPosition = [1, 0, 1] });
        writer.SaveLapTime(1, 60, 20, 20, 20, true);
        writer.SaveTelemetry(new TelemetryRecord { Lap = 2, LapTime = 1, Speed = 20, Gear = 2, LapDistance = 100, WorldPosition = [1, 0, 1] });
        writer.SaveTelemetry(new TelemetryRecord { Lap = 2, LapTime = 90, Speed = 20, Gear = 2, LapDistance = 100, WorldPosition = [1, 0, 1] });
        writer.SaveLapTime(2, 90, 30, 30, 30, true); writer.EndSession();
        var unsynced = writer.StartSession("Unsynced fixture", "Car", "Practice", gameName: "Fixture");
        writer.SaveTelemetry(new TelemetryRecord { Lap = 1, LapTime = 10, Speed = 10 }); writer.EndSession();
        var variant = writer.StartSession("Retention fixture", "Car", "Practice", trackVariation: "Historic", gameName: "Other game");
        writer.EndSession();
        var sessions = writer.GetAllSessions();
        check("Dashboard sessions preserve game and circuit variation", sessions.Any(s => s.Id == recording && s.Game == "Fixture" && s.TrackVariation == "")
            && sessions.Any(s => s.Id == variant && s.Game == "Other game" && s.TrackVariation == "Historic"), null);
        using (var replay = new RecordedSessionReader(path, new[] { recording }))
        {
            var connected = replay.TryConnect(); var frame = replay.ReadTelemetry();
            check("Native replay reads the writer's telemetry and gear", connected && replay.TotalFrames == 4 && frame is { Gear: 3, Speed: 30 }, null);
        }
        using (var setup = LocalTelemetryDatabase.CreateConnection(path, readOnly: false))
        {
            setup.Open(); using var change = setup.CreateCommand();
            change.CommandText = "UPDATE sessions SET started_at='2000-01-01T00:00:00'; UPDATE telemetry SET synced=1 WHERE session_id=@id";
            change.Parameters.AddWithValue("@id", recording); change.ExecuteNonQuery();
        }
        var dry = TelemetryRetention.Run(path, apply: false, vacuum: false);
        check("Retention preview keeps the best lap and waits for unsynced data", dry.Rows == 2 && dry.WaitingForSync == 1, null);
        var applied = TelemetryRetention.Run(path, apply: true, vacuum: false);
        using (var retained = new RecordedSessionReader(path, new[] { recording }))
        using (var pending = new RecordedSessionReader(path, new[] { unsynced }))
            check("Retention only removes the old slower lap; replay and unsynced rows survive", applied.Rows == 2 && retained.TotalFrames == 2 && pending.TotalFrames == 1 && writer.GetLapTimesForSession(recording).Count == 2, null);

    }
    private static string? Read(DbConnection connection)
    {
        using var cmd = connection.CreateCommand(); cmd.CommandText = "SELECT setting_value FROM coach_settings WHERE setting_key='durability_fixture'";
        return cmd.ExecuteScalar() as string;
    }
    public static int ReadChild(string path)
    {
        using var reader = LocalTelemetryDatabase.CreateConnection(path, readOnly: true); reader.Open();
        return Read(reader) == "after-reader-close" ? 0 : 1;
    }
}
