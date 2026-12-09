using System.Text.Json;
using PitCrewSharp.Services;

internal static class VrPreferencesTests
{
    public static void Run(Action<string, bool, string?> check)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew");
        if (!Path.GetFullPath(folder).StartsWith(Path.GetFullPath(home) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("The native preferences test must remain in its own container HOME.");
        string path = Path.Combine(folder, "vr_settings.json");
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException("A fresh preferences profile is required; refusing to overwrite existing settings.");
        var first = new VrSettings { Enabled = false, OverlayWidthMeters = 1.3f, OverlayDistance = 3.2f,
            OverlayHeightOffset = -.7f, OverlayAlpha = .6f, DashboardEnabled = false, MiniHudMode = true, WorldLocked = false };
        bool saved = first.TrySave("Fixture A", out string? error);
        var loaded = VrSettings.Load("Fixture B");
        check("Native preferences: actual XDG Save/Load keeps all VR fields across account names", saved && error == null
            && !loaded.Enabled && loaded.OverlayWidthMeters == 1.3f && loaded.OverlayDistance == 3.2f
            && loaded.OverlayHeightOffset == -.7f && loaded.OverlayAlpha == .6f && !loaded.DashboardEnabled
            && loaded.MiniHudMode && !loaded.WorldLocked, error);
        check("Native preferences: serialized machine settings are valid JSON in the isolated user home", File.Exists(path)
            && JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.GetProperty("WorldLocked").GetBoolean() == false, path);
        var invalid = new VrSettings { OverlayWidthMeters = float.NaN, OverlayDistance = float.PositiveInfinity,
            OverlayHeightOffset = float.NegativeInfinity, OverlayAlpha = -50 };
        saved = invalid.TrySave(null, out error); loaded = VrSettings.Load(null);
        check("Native preferences: nonfinite values cannot poison saved JSON or the next renderer startup", saved
            && loaded.OverlayWidthMeters == .8f && loaded.OverlayDistance == 2f && loaded.OverlayHeightOffset == -.3f
            && loaded.OverlayAlpha == .1f, error);
        File.WriteAllText(path, "{\"OverlayWidthMeters\":500,\"OverlayDistance\":-4,\"OverlayHeightOffset\":99,\"OverlayAlpha\":90}");
        loaded = VrSettings.Load(null);
        check("Native preferences: an existing extreme-value JSON is bounded when loaded", loaded.OverlayWidthMeters == 2f
            && loaded.OverlayDistance == .5f && loaded.OverlayHeightOffset == 1.5f && loaded.OverlayAlpha == 1f, null);
        first.TrySave(null, out _);
        byte[] previous = File.ReadAllBytes(path);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            bool failed = !new VrSettings { OverlayDistance = 4.8f }.TrySave(null, out error);
            check("Native preferences: a genuinely readonly directory rejects Save and retains the previous JSON", failed
                && !string.IsNullOrWhiteSpace(error) && previous.SequenceEqual(File.ReadAllBytes(path)), error);
        }
        finally { File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        string backup = path + ".owned-backup";
        File.Move(path, backup); Directory.CreateDirectory(path);
        try
        {
            bool failed = !new VrSettings().TrySave(null, out error);
            check("Native preferences: an incompatible target directory fails without replacing it or leaving temporary files", failed
                && Directory.Exists(path) && !Directory.EnumerateFiles(folder, ".vr-settings-*.tmp").Any(), error);
        }
        finally { Directory.Delete(path); File.Move(backup, path); }
        bool[] writes = new bool[2];
        Parallel.Invoke(() => writes[0] = new VrSettings { OverlayWidthMeters = 1.1f, OverlayDistance = 2.1f }.TrySave(null, out _),
                        () => writes[1] = new VrSettings { OverlayWidthMeters = 1.9f, OverlayDistance = 4.9f }.TrySave(null, out _));
        loaded = VrSettings.Load(null);
        check("Native preferences: concurrent atomic saves leave one complete record and no private temp files", writes.All(value => value)
            && ((loaded.OverlayWidthMeters == 1.1f && loaded.OverlayDistance == 2.1f)
                || (loaded.OverlayWidthMeters == 1.9f && loaded.OverlayDistance == 4.9f))
            && !Directory.EnumerateFiles(folder, ".vr-settings-*.tmp").Any(), null);
        File.WriteAllText(path, "invalid fixture JSON");
        loaded = VrSettings.Load(null);
        check("Native preferences: malformed JSON recovers to safe defaults", loaded.OverlayWidthMeters == .8f
            && loaded.OverlayDistance == 2f && loaded.WorldLocked, null);
        string explicitFolder = Path.Combine(home, "isolated-machine-preferences");
        var explicitSettings = VrSettings.LoadFromDirectory(explicitFolder); explicitSettings.OverlayWidthMeters = 1.73f;
        bool explicitSaved = explicitSettings.TrySave(null, out error);
        check("Native preferences: an explicit machine directory roundtrips without importing the default home", explicitSaved
            && VrSettings.LoadFromDirectory(explicitFolder).OverlayWidthMeters == 1.73f
            && File.ReadAllText(path) == "invalid fixture JSON", error);
        File.Delete(path); // This file did not exist before this isolated fixture began.
    }
}
