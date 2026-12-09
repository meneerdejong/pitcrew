using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Services;

internal static class UpgradeUserProbe
{
    public static async Task<int> Run(string oldArchive, string newArchive, string destination)
    {
        var checks = new Dictionary<string, bool>();
        string? error = null;
        string? settingsSource = null, previousSettingsModelHash = null;
        try
        {
            checks["previous_archive_matches_verified_87da1328_baseline"] = Hash(oldArchive).Equals("e2c42b27f397ef98a0303019fae3c1009633501e4a4499a50d46fc2c9f2898ee", StringComparison.OrdinalIgnoreCase);
            checks["replacement_is_a_different_actual_package"] = Hash(oldArchive) != Hash(newArchive);
            if (!checks.Values.All(value => value)) throw new IOException("Upgrade requires the exact verified previous archive and a different candidate.");
            string expectedAssembly = ArchiveAssemblyHash(newArchive);
            string directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
            checks["previous_archive_normal_GIO_start_and_zero_exit"] = await InstalledUserProbe.Run(oldArchive, Path.Combine(directory, "before-upgrade.json"), requireVrAssets: false, enforceWindowBounds: false) == 0;
            if (!checks.Values.All(value => value)) throw new IOException("Previous package startup failed; upgrade cannot be claimed.");
            string home = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? Path.Combine(home, ".local/share");
            string root = Path.Combine(data, "PitCrew"), profile = Path.Combine(root, "Anonymous");
            string databasePath = Path.Combine(profile, "telemetry.db");
            long session;
            using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ConnectionString))
            {
                database.Open(); using var command = database.CreateCommand();
                // Insert only into the schema created by the actual old application. No current Store.Initialize
                // or migration code runs before the replacement app opens this database itself.
                command.CommandText = "INSERT INTO sessions(track,car,session_type,started_at,ended_at) VALUES('Upgrade fixture track','Upgrade fixture car','Practice',@now,@now); SELECT last_insert_rowid();";
                command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o")); session = (long)command.ExecuteScalar()!;
                command.CommandText = "INSERT INTO coach_settings(setting_key,setting_value,updated_at,synced) VALUES('release_upgrade_fixture','owned-local-history',@now,0)"; command.ExecuteNonQuery();
            }
            string settingsPath = Path.Combine(profile, "desktop_settings.json");
            string previousApp = Path.Combine(home, "apps/PitCrew $ literal % path/PitCrew");
            JsonObject settings;
            if (File.Exists(settingsPath)) { settings = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject(); settingsSource = "old_app_file"; }
            else
            {
                // An unchanged first-run app legitimately has no autosaved settings file. Obtain that exact
                // old public settings model from the pinned previous binary, not the current harness model.
                // This instantiates a plain preferences object; no old/current Store or migration is run.
                var oldSettingsAssembly = Assembly.LoadFile(Path.Combine(previousApp, "PitCrew.Services.dll"));
                previousSettingsModelHash = Hash(oldSettingsAssembly.Location); settingsSource = "reflected_old_defaults";
                var type = oldSettingsAssembly.GetType("PitCrewSharp.Services.Desktop.LinuxDesktopSettings", throwOnError: true)!;
                var defaults = Activator.CreateInstance(type)!;
                settings = JsonSerializer.SerializeToNode(defaults, type)!.AsObject();
            }
            foreach (string key in new[] { "Language", "Volume", "VoicesEnabled", "AutoSync", "TalkBackEnabled" })
                if (!settings.ContainsKey(key)) throw new InvalidDataException("Previous real settings schema lacks " + key);
            if ((string?)settings["Language"] == "de" || (float?)settings["Volume"] == .37f
                || (bool?)settings["VoicesEnabled"] == false || (bool?)settings["AutoSync"] == false || (bool?)settings["TalkBackEnabled"] == false)
                throw new InvalidDataException("The previous package must first create distinct real default settings.");
            settings["Language"] = "de"; settings["Volume"] = .37f; settings["VoicesEnabled"] = false;
            settings["AutoSync"] = false; settings["TalkBackEnabled"] = false;
            File.WriteAllText(settingsPath, settings.ToJsonString());
            string desktop = Path.Combine(data, "applications/pitcrew.desktop");
            byte[] oldLauncher = File.ReadAllBytes(desktop);
            string appFolder = Path.Combine(home, "apps/PitCrew $ literal % path/PitCrew");
            string oldAssembly = Hash(Path.Combine(appFolder, "PitCrew.Linux.dll"));
            string oldVersion = FileVersionInfo.GetVersionInfo(Path.Combine(appFolder, "PitCrew.Linux.dll")).ProductVersion!.Split('+')[0];
            checks["replacement_archive_normal_GIO_start_and_zero_exit"] = await InstalledUserProbe.Run(newArchive, Path.Combine(directory, "after-upgrade.json"), upgrade: true, writePreferenceFixture: false) == 0;
            checks["running_replacement_files_match_the_new_archive_and_differ_from_old"] = expectedAssembly == Hash(Path.Combine(appFolder, "PitCrew.Linux.dll")) && expectedAssembly != oldAssembly;
            using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString))
            {
                database.Open(); using var command = database.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sessions WHERE id=@id AND track='Upgrade fixture track'"; command.Parameters.AddWithValue("@id", session);
                checks["existing_local_session_retained_in_same_database"] = (long)command.ExecuteScalar()! == 1;
                command.CommandText = "SELECT setting_value FROM coach_settings WHERE setting_key='release_upgrade_fixture'";
                checks["existing_coach_preference_retained"] = (string?)command.ExecuteScalar() == "owned-local-history";
            }
            var restored = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
            checks["owned_profile_settings_fixture_file_values_retained"] = (string?)restored["Language"] == "de" && (float?)restored["Volume"] == .37f && (bool?)restored["VoicesEnabled"] == false && (bool?)restored["AutoSync"] == false && (bool?)restored["TalkBackEnabled"] == false;
            var vr = VrSettings.Load(null);
            checks["owned_machine_preference_fixture_file_values_retained"] = !vr.WorldLocked && vr.OverlayWidthMeters == 1.37f && vr.OverlayAlpha == .63f;
            checks["same_user_menu_entry_points_to_same_installation"] = oldLauncher.SequenceEqual(File.ReadAllBytes(desktop));
            string newVersion = FileVersionInfo.GetVersionInfo(Path.Combine(appFolder, "PitCrew.Linux.dll")).ProductVersion!.Split('+')[0];
            checks["application_version_unchanged"] = oldVersion == newVersion;
        }
        catch (Exception exception) { error = exception.ToString(); checks["upgrade_exception"] = false; }
        bool success = checks.Values.All(value => value);
        var report = new { success, scope = "Owned fresh Linux uid/home: real old/new GIO startup and zero kernel wait status, archive replacement preserves local SQLite/settings; no game/headset claim",
            old_archive_sha256 = Hash(oldArchive), new_archive_sha256 = Hash(newArchive), settings_source = settingsSource,
            previous_settings_model_sha256 = previousSettingsModelHash,
            settings_claim = "Owned fixture file values retained; old-default fallback uses old public model, not an old serializer compatibility claim. Language consumption requires the separate compositor screenshot review.",
            checks, error };
        File.WriteAllText(destination, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(File.ReadAllText(destination));
        return success ? 0 : 1;
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private static string ArchiveAssemblyHash(string path)
    {
        using var file = File.OpenRead(path); using var gzip = new GZipStream(file, CompressionMode.Decompress); using var archive = new TarReader(gzip);
        while (archive.GetNextEntry() is { } entry)
            if (entry.Name.TrimStart('.', '/') == "PitCrew/PitCrew.Linux.dll" && entry.DataStream != null)
                return Convert.ToHexString(SHA256.HashData(entry.DataStream));
        throw new InvalidDataException("Candidate archive has no actual desktop assembly.");
    }
}
