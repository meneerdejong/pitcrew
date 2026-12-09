using System.Data.Common;

namespace PitCrewSharp.Services;

/// <summary>All Linux connections to telemetry.db share the writer's SQLite library and its POSIX lock bookkeeping.</summary>
public static class LocalTelemetryDatabase
{
    public static DbConnection CreateConnection(string path, bool readOnly, bool pooling = true, int timeout = 30)
    {
        if (OperatingSystem.IsLinux())
        {
            // Loading a second SQLite implementation for this same file can unlink the live writer's
            // WAL/shm files when a reader closes. Never mix SQLite.Interop and e_sqlite3 on Linux.
            var native = new System.Data.SQLite.SQLiteConnectionStringBuilder
            {
                FullUri = new Uri(Path.GetFullPath(path)).AbsoluteUri,
                Version = 3, ReadOnly = readOnly, FailIfMissing = true, Pooling = false, DefaultTimeout = timeout
            };
            return new System.Data.SQLite.SQLiteConnection(native.ConnectionString);
        }
        return new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = readOnly ? Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly : Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite,
            Pooling = pooling, DefaultTimeout = timeout
        }.ConnectionString);
    }

    public static void ClearPool(DbConnection connection)
    {
        if (connection is Microsoft.Data.Sqlite.SqliteConnection managed) Microsoft.Data.Sqlite.SqliteConnection.ClearPool(managed);
        else if (connection is System.Data.SQLite.SQLiteConnection native) System.Data.SQLite.SQLiteConnection.ClearPool(native);
    }
}

/// <summary>The shared read queries use the same named parameters with either desktop provider.</summary>
public static class LocalTelemetryParameters
{
    public static DbParameter AddWithValue(this DbParameterCollection parameters, string name, object? value) => parameters switch
    {
        System.Data.SQLite.SQLiteParameterCollection native => native.AddWithValue(name, value ?? DBNull.Value),
        Microsoft.Data.Sqlite.SqliteParameterCollection managed => managed.AddWithValue(name, value ?? DBNull.Value),
        _ => throw new NotSupportedException("Unsupported telemetry database provider")
    };
}
