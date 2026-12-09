using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Services.Integrations.BeamNG;

/// <summary>
/// Installeert de PitCrew-koppeling (pitcrew.lua) als mod in BeamNG.drive.
///
/// BeamNG laadt eigen UDP-protocollen uit lua/vehicle/protocols/ in een mod-zip. Dit
/// schrijft alleen die ene zip in de mods-map; instellingen van BeamNG blijven
/// onaangeroerd. "Other protocols" aanzetten doet de speler zelf in BeamNG: dat is
/// een keuze in het spel, niet iets om stil voor iemand om te zetten.
/// </summary>
public static class BeamNGIntegration
{
    public static string? SelectedUserFolder { get; set; }
    public const string ModFileName = "pitcrew.zip";

    /// <summary>
    /// Wat er in de mod-zip zit: het telemetrieprotocol, de drift-AI die een auto
    /// zelf laat driften zodat je een tandempartner hebt (die doet uit zichzelf niets -
    /// hij moet eerst geladen en gestart worden op een specifiek voertuig), en de
    /// spelstand uit de game-engine (missie, rallyproef) met het modScript dat die laadt.
    /// </summary>
    private static readonly (string Resource, string Entry)[] ModFiles =
    {
        ("PitCrew.BeamNG.pitcrew.lua", "lua/vehicle/protocols/pitcrew.lua"),
        ("PitCrew.BeamNG.pitcrew_driftai.lua", "lua/vehicle/extensions/pitcrewDriftAi.lua"),
        ("PitCrew.BeamNG.pitcrew_game.lua", "lua/ge/extensions/pitcrewGame.lua"),
        ("PitCrew.BeamNG.pitcrew_modscript.lua", "scripts/pitcrew/modScript.lua"),
    };

    public enum InstallState { GameNotFound, NotInstalled, Outdated, Installed }

    public sealed record InstallResult(bool Success, IReadOnlyList<string> Paths, string? Error);

    /// <summary>De mods-mappen van BeamNG op deze pc (alleen mappen waarvan de gebruikersmap bestaat).</summary>
    public static IReadOnlyList<string> FindModsFolders() => FindUserFolders().Select(p => Path.Combine(p, "mods")).ToArray();

    public static IReadOnlyList<string> FindUserFolders()
    {
        var result = new List<string>();
        void Add(string? userFolder)
        {
            if (string.IsNullOrEmpty(userFolder) || !Directory.Exists(userFolder)) return;
            var full = Path.GetFullPath(userFolder);
            if (!result.Contains(full, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)) result.Add(full);
        }

        var overridePath = SelectedUserFolder;
        if (!string.IsNullOrWhiteSpace(overridePath) && NormalizeUserFolder(overridePath) is { } selected) { Add(selected); return result; }
        overridePath = Environment.GetEnvironmentVariable("BNG_USER_DIR");
        if (!string.IsNullOrWhiteSpace(overridePath) && NormalizeUserFolder(overridePath) is { } configured) { Add(configured); return result; }
        var localFolders = new List<string> { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
        if (!OperatingSystem.IsWindows()) localFolders.AddRange(ProtonPaths.LocalAppData("284160"));
        foreach (var localAppData in localFolders.Distinct(StringComparer.Ordinal))
        {

        // 1. Een zelf gekozen gebruikersmap (UserPath in startup.ini naast het spel).
        var customUserPath = ReadCustomUserPath(localAppData);
        if (customUserPath != null)
        {
            var current = Path.Combine(customUserPath, "current");
            Add(Directory.Exists(current) ? current : customUserPath);
        }

        // 2. Huidige indeling (sinds 0.32): %LOCALAPPDATA%\BeamNG\BeamNG.drive\current
        Add(Path.Combine(localAppData, "BeamNG", "BeamNG.drive", "current"));

        // 3. Oudere indeling: %LOCALAPPDATA%\BeamNG.drive\<versie>. Alleen als er geen
        //    nieuwere is: na een upgrade blijft die oude map vaak gewoon staan.
        var legacyRoot = Path.Combine(localAppData, "BeamNG.drive");
        if (result.Count == 0 && Directory.Exists(legacyRoot))
        {
            var newest = Directory.GetDirectories(legacyRoot)
                .Where(d => Version.TryParse(Path.GetFileName(d), out _))
                .OrderByDescending(d => Version.Parse(Path.GetFileName(d)))
                .FirstOrDefault();
            Add(newest);
        }
        }
        return result;
    }

    public static InstallState GetState()
    {
        var folders = FindModsFolders();
        if (folders.Count == 0) return InstallState.GameNotFound;

        bool anyInstalled = false, anyOutdated = false;
        foreach (var folder in folders)
        {
            var zip = Path.Combine(folder, ModFileName);
            if (!File.Exists(zip)) continue;
            anyInstalled = true;
            foreach (var (resource, entry) in ModFiles)
            {
                var installed = ReadInstalledEntry(zip, entry) ?? Array.Empty<byte>();
                if (!Hash(LoadResource(resource)).SequenceEqual(Hash(installed)))
                    anyOutdated = true;
            }
        }
        return !anyInstalled ? InstallState.NotInstalled
             : anyOutdated ? InstallState.Outdated
             : InstallState.Installed;
    }

    /// <summary>Schrijft pitcrew.zip in elke gevonden mods-map (nieuw of bijgewerkt).</summary>
    public static InstallResult Install(string? chosenUserFolder = null)
    {
        IReadOnlyList<string> folders = chosenUserFolder == null ? FindModsFolders()
            : NormalizeUserFolder(chosenUserFolder) is { } chosen ? [Path.Combine(chosen, "mods")] : [];
        if (folders.Count == 0)
            return new InstallResult(false, Array.Empty<string>(), "BeamNG.drive-gebruikersmap niet gevonden");

        var written = new List<string>();
        foreach (var folder in folders)
        {
            var target = Path.Combine(folder, ModFileName);
            var temp = target + ".tmp";
            try
            {
                Directory.CreateDirectory(folder);
                using (var stream = File.Create(temp))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    foreach (var (resource, entryPath) in ModFiles)
                    {
                        var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
                        using var entryStream = entry.Open();
                        entryStream.Write(LoadResource(resource));
                    }
                }
                // Eerst volledig wegschrijven, dan pas vervangen: BeamNG mag nooit een
                // halve zip tegenkomen.
                File.Move(temp, target, overwrite: true);
                written.Add(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(temp); } catch (Exception) { /* opruimen mag mislukken */ }
                // Draait BeamNG, dan houdt het een al geladen zip vast.
                return new InstallResult(false, written, ex.Message);
            }
        }
        return new InstallResult(true, written, null);
    }

    private static string? NormalizeUserFolder(string chosen)
    {
        var full = Path.GetFullPath(chosen).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetFileName(full).Equals("mods", StringComparison.OrdinalIgnoreCase)) full = Path.GetDirectoryName(full) ?? full;
        if (Directory.Exists(Path.Combine(full, "current"))) full = Path.Combine(full, "current");
        if (!Directory.Exists(full)) return null;
        var marker = Path.GetFileName(full);
        return marker.Equals("current", StringComparison.OrdinalIgnoreCase) || Version.TryParse(marker, out _)
            || new[] { "mods", "settings", "vehicles", "levels" }.Any(d => Directory.Exists(Path.Combine(full, d))) ? full : null;
    }

    private static string? ReadCustomUserPath(string localAppData)
    {
        try
        {
            // BeamNG.drive.ini vertelt waar het spel staat; startup.ini daar kan UserPath zetten.
            var ini = Path.Combine(localAppData, "BeamNG", "BeamNG.drive.ini");
            if (!File.Exists(ini)) return null;
            var installPath = File.ReadLines(ini)
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.StartsWith("installPath", StringComparison.OrdinalIgnoreCase))
                ?.Split('=', 2).ElementAtOrDefault(1)?.Trim();
            if (string.IsNullOrEmpty(installPath)) return null;
            string? prefix = null;
            if (!OperatingSystem.IsWindows() && installPath.Length > 2 && installPath[1] == ':')
            {
                var users = localAppData.Replace('\\', '/').LastIndexOf("/drive_c/users/", StringComparison.Ordinal);
                if (users < 0) return null;
                prefix = localAppData[..users];
                installPath = ProtonPaths.Resolve(installPath, prefix);
                if (installPath == null) return null;
            }

            var startup = Path.Combine(installPath, "startup.ini");
            if (!File.Exists(startup)) return null;
            var userPath = File.ReadLines(startup)
                .Select(l => l.Trim())
                .Where(l => !l.StartsWith(';'))
                .FirstOrDefault(l => l.StartsWith("UserPath", StringComparison.OrdinalIgnoreCase))
                ?.Split('=', 2).ElementAtOrDefault(1)?.Trim();
            if (string.IsNullOrEmpty(userPath)) return null;
            if (prefix != null && userPath.Length > 2 && userPath[1] == ':') return ProtonPaths.Resolve(userPath, prefix);
            return Path.IsPathRooted(userPath) ? userPath : Path.GetFullPath(Path.Combine(installPath, userPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static byte[] LoadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Resource {name} ontbreekt");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static byte[]? ReadInstalledEntry(string zipPath, string entryPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.GetEntry(entryPath);
            if (entry == null) return null;
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[] Hash(byte[] data) => SHA256.HashData(data);
}
