using System.Data.SQLite;

namespace PitCrewSharp.Services;

public partial class LocalTelemetryStore
{
    /// <summary>Keep related per-profile coach settings together, including on a process interruption.</summary>
    public void SaveCoachSettingsAtomically(IReadOnlyDictionary<string, string> values, bool durable = false)
    {
        if (_connection == null) throw new InvalidOperationException("Profile storage is not initialized.");
        long previousSynchronous = -1;
        if (durable)
        {
            using var pragma = _connection.CreateCommand();
            pragma.CommandText = "PRAGMA synchronous";
            previousSynchronous = Convert.ToInt64(pragma.ExecuteScalar());
            pragma.CommandText = "PRAGMA synchronous=FULL";
            pragma.ExecuteNonQuery();
        }
        try
        {
            using var transaction = _connection.BeginTransaction();
            foreach (var (key, value) in values)
            {
                using var command = new SQLiteCommand(@"INSERT INTO coach_settings (setting_key, setting_value, updated_at, synced)
                    VALUES (@key, @value, @now, 0) ON CONFLICT(setting_key) DO UPDATE SET
                    setting_value = @value, updated_at = @now, synced = 0", _connection, transaction);
                command.Parameters.AddWithValue("@key", key); command.Parameters.AddWithValue("@value", value);
                command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o")); command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        finally
        {
            if (previousSynchronous is >= 0 and <= 3)
            {
                try
                {
                    using var pragma = _connection.CreateCommand();
                    pragma.CommandText = "PRAGMA synchronous=" + previousSynchronous;
                    pragma.ExecuteNonQuery();
                }
                catch (SQLiteException error) { System.Diagnostics.Debug.WriteLine("Restore SQLite synchronous: " + error.Message); }
            }
        }
    }
}
