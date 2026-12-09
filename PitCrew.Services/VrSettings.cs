using System;
using System.IO;
using System.Text.Json;

namespace PitCrewSharp.Services
{
    /// <summary>
    /// VR overlay settings, persisted to vr_settings.json.
    ///
    /// The headset belongs to the PC, not to a PitCrew account: the file used to sit in the profile folder only, and when the
    /// profile "André" became "André de Jong" VR started switched off on every start ("we lost VR along the way", October
    /// 2026). Now one file per PC (%LOCALAPPDATA%\PitCrew\vr_settings.json); an older per-profile file is taken over once.
    /// VR is on by default: it only watches for SteamVR and does nothing until a headset is there.
    /// </summary>
    public class VrSettings
    {
        public bool Enabled { get; set; } = true;
        public float OverlayWidthMeters { get; set; } = 0.8f;
        public float OverlayDistance { get; set; } = 2.0f;
        public float OverlayHeightOffset { get; set; } = -0.3f;
        public float OverlayAlpha { get; set; } = 0.8f;
        public bool AutoSwitchAudio { get; set; } = true;
        public bool DashboardEnabled { get; set; } = true;
        public bool MiniHudMode { get; set; } = false;
        public bool WorldLocked { get; set; } = true;
        private string? _settingsPathOverride;
        [System.Text.Json.Serialization.JsonIgnore]
        public string StoragePath => _settingsPathOverride ?? GetSettingsPath();

        private static string PitCrewFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew");

        private static string GetSettingsPath() => Path.Combine(PitCrewFolder, "vr_settings.json");

        /// <summary>Explicit machine directory for an isolated desktop/test installation; never imports another home.</summary>
        public static VrSettings LoadFromDirectory(string directory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(directory);
            var path = Path.Combine(Path.GetFullPath(directory), "vr_settings.json");
            VrSettings? settings = null;
            try { if (File.Exists(path)) settings = JsonSerializer.Deserialize<VrSettings>(File.ReadAllText(path)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            { System.Diagnostics.Debug.WriteLine("VrSettings: " + error.GetType().Name); }
            settings ??= new VrSettings(); settings._settingsPathOverride = path; settings.Normalize(); return settings;
        }

        /// <summary>
        /// The file to read: this PC's, else the current profile's, else the newest of any profile (taken over from versions
        /// that kept it per profile).
        /// </summary>
        private static string? FindSettingsFile(string? username)
        {
            if (File.Exists(GetSettingsPath())) return GetSettingsPath();
            if (!string.IsNullOrEmpty(username))
            {
                var own = Path.Combine(PitCrewFolder, "Users", UserFolders.FolderName(username, Path.Combine(PitCrewFolder, "Users")), "vr_settings.json");
                if (File.Exists(own)) return own;
            }
            var users = Path.Combine(PitCrewFolder, "Users");
            if (!Directory.Exists(users)) return null;
            return Directory.GetFiles(users, "vr_settings.json", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }

        /// <summary>Load VR settings (defaults when there is no file anywhere)</summary>
        public static VrSettings Load(string? username)
        {
            try
            {
                string? path = FindSettingsFile(username);
                if (path != null)
                {
                    string json = File.ReadAllText(path);
                    var settings = JsonSerializer.Deserialize<VrSettings>(json);
                    if (settings != null)
                    {
                        System.Diagnostics.Debug.WriteLine($"VrSettings: Loaded from {path}");
                        settings.Normalize();
                        return settings;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VrSettings: Load error: {ex.Message}");
            }

            return new VrSettings(); // Return defaults
        }

        /// <summary>Save VR settings for this PC (the username is no longer part of where)</summary>
        public void Save(string? username)
        {
            if (!TrySave(username, out var error))
                System.Diagnostics.Debug.WriteLine($"VrSettings: Save error: {error}");
        }

        /// <summary>Atomic machine preferences; a failed write leaves the previous JSON intact.</summary>
        public bool TrySave(string? username, out string? error)
        {
            string? temporary = null;
            try
            {
                Normalize();
                string path = StoragePath;
                string? dir = Path.GetDirectoryName(path);
                if (dir != null && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions
                {
                    WriteIndented = true
                });
                temporary = Path.Combine(dir!, ".vr-settings-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false)))
                {
                    writer.Write(json); writer.Flush(); file.Flush(true);
                }
                File.Move(temporary, path, overwrite: true); temporary = null;
                System.Diagnostics.Debug.WriteLine($"VrSettings: Saved to {path}");
                error = null; return true;
            }
            catch (Exception ex)
            {
                error = ex.Message; return false;
            }
            finally { if (temporary != null) try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private void Normalize()
        {
            static float Bounded(float value, float fallback, float minimum, float maximum) =>
                float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;
            OverlayWidthMeters = Bounded(OverlayWidthMeters, .8f, .3f, 2f);
            OverlayDistance = Bounded(OverlayDistance, 2f, .5f, 5f);
            OverlayHeightOffset = Bounded(OverlayHeightOffset, -.3f, -1.5f, 1.5f);
            OverlayAlpha = Bounded(OverlayAlpha, .8f, .1f, 1f);
        }
    }
}
