using System.Data.SQLite;

namespace PitCrewSharp.Services;

public partial class LocalTelemetryStore
{
    /// <summary>Persist related local preferences together so privacy changes and queued results cannot diverge.</summary>
    public void SaveExperimentSettingsAtomically(IReadOnlyDictionary<string, string> values)
    {
        if (_connection == null) throw new InvalidOperationException("The profile database is not open");
        using var transaction = _connection.BeginTransaction();
        try
        {
            foreach (var (key, value) in values)
            {
                using var cmd = new SQLiteCommand(@"INSERT INTO coach_settings (setting_key, setting_value, updated_at, synced)
                    VALUES (@key, @value, @now, 0) ON CONFLICT(setting_key) DO UPDATE SET
                    setting_value = @value, updated_at = @now, synced = 0", _connection);
                cmd.Parameters.AddWithValue("@key", key); cmd.Parameters.AddWithValue("@value", value);
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o")); cmd.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch { transaction.Rollback(); throw; }
    }
}
