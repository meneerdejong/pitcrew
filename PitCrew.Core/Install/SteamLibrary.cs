using System.IO;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PitCrewSharp.Core.Install;

/// <summary>
/// Waar Steam zijn spellen heeft staan. Steam kan meerdere bibliotheken hebben (een
/// tweede schijf), dus alleen naar Program Files kijken is niet genoeg.
///
/// Dit stond eerst alleen in Ams2Install; sinds de koppeling voor Assetto Corsa heeft
/// een tweede plek hetzelfde nodig, dus het staat hier één keer.
/// </summary>
public static class SteamLibrary
{
    /// <summary>
    /// Mogelijke installatiemappen van een spel, in volgorde van waarschijnlijkheid.
    /// Bestaan wordt hier niet gecontroleerd: de aanroeper weet waaraan hij een echte
    /// installatie herkent.
    /// </summary>
    /// <param name="relativeGameDir">Pad onder de bibliotheek, bv. steamapps\common\assettocorsa.</param>
    public static IEnumerable<string> GameFolders(string relativeGameDir)
    {
        // Written the Windows way (steamapps\common\...); on Linux a backslash is just a character in a name.
        if (!OperatingSystem.IsWindows()) relativeGameDir = relativeGameDir.Replace('\\', '/');

        foreach (var steamPath in InstallPaths())
        {
            yield return Path.Combine(steamPath, relativeGameDir);

            var vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
            if (!TryReadFile(vdf, out var content)) continue;
            foreach (var library in ParseLibraryFolderPaths(content))
                yield return Path.Combine(library, relativeGameDir);
        }

        // Vangnet als het register niets oplevert.
        if (!OperatingSystem.IsWindows()) yield break;
        yield return Path.Combine(@"C:\Program Files (x86)\Steam", relativeGameDir);
        yield return Path.Combine(@"C:\Program Files\Steam", relativeGameDir);
    }

    /// <summary>Waar Steam zelf staat, volgens het register.</summary>
    public static IEnumerable<string> InstallPaths()
    {
        if (!OperatingSystem.IsWindows())
        {
            foreach (var path in LinuxInstallPaths()) yield return path;
            yield break;
        }

        if (TryReadRegistryString(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath", out var userPath))
            yield return userPath!.Replace('/', '\\');

        if (TryReadRegistryString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", out var machinePath)
            || TryReadRegistryString(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath", out machinePath))
            yield return machinePath!.Replace('/', '\\');
    }

    /// <summary>Haalt elke <c>"path"  "C:\\..."</c>-regel uit een Steam libraryfolders.vdf.
    /// Bewust een simpele regex i.p.v. een volledige VDF-parser - dit is het enige veld
    /// dat we nodig hebben.</summary>
    public static IEnumerable<string> ParseLibraryFolderPaths(string vdfContent)
    {
        foreach (Match m in Regex.Matches(vdfContent, "\"path\"\\s*\"([^\"]+)\""))
            yield return m.Groups[1].Value.Replace("\\\\", "\\");
    }

    /// <summary>
    /// Linux has no registry: Steam is in one of a few known places. ~/.steam/steam and ~/.steam/root are links Steam makes
    /// itself (to ~/.local/share/Steam on most distributions); the Flatpak keeps everything in its own folder. Only the ones
    /// that are there.
    /// </summary>
    private static IEnumerable<string> LinuxInstallPaths()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) yield break;
        foreach (var relative in new[] { ".steam/steam", ".steam/root", ".local/share/Steam", ".var/app/com.valvesoftware.Steam/.local/share/Steam" })
        {
            var path = Path.Combine(home, relative);
            if (Directory.Exists(path)) yield return path;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryReadRegistryString(RegistryKey hive, string subKey, string valueName, out string? value)
    {
        value = null;
        try
        {
            using var key = hive.OpenSubKey(subKey);
            value = key?.GetValue(valueName) as string;
        }
        catch (Exception)
        {
            // Best-effort omgevingsdetectie: ontbrekende sleutel of geen rechten is geen fout.
        }
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool TryReadFile(string path, out string content)
    {
        content = string.Empty;
        if (!File.Exists(path)) return false;
        try { content = File.ReadAllText(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
