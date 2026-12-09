using System.IO;

namespace PitCrewSharp.Core.Install;

/// <summary>Known Steam libraries and Wine profile folders. Never scans whole disks or creates a prefix.</summary>
public static class ProtonPaths
{
    public static IReadOnlyList<string> LibraryRoots(IEnumerable<string>? steamRoots = null)
    {
        var result = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var root in steamRoots ?? SteamLibrary.InstallPaths())
        {
            if (!Directory.Exists(root)) continue;
            result.Add(Path.GetFullPath(root));
            try
            {
                var file = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                if (File.Exists(file)) foreach (var path in SteamLibrary.ParseLibraryFolderPaths(File.ReadAllText(file)))
                    if (Path.IsPathRooted(path) && Directory.Exists(path)) result.Add(Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return result.ToArray();
    }

    public static IEnumerable<string> Prefixes(string appId, IEnumerable<string>? libraries = null)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in libraries ?? LibraryRoots())
        {
            var path = Path.Combine(root, "steamapps", "compatdata", appId, "pfx");
            if (Directory.Exists(path) && found.Add(Path.GetFullPath(path))) yield return path;
        }
        var wine = Environment.GetEnvironmentVariable("WINEPREFIX");
        if (!string.IsNullOrEmpty(wine) && Path.IsPathRooted(wine) && Directory.Exists(wine) && found.Add(Path.GetFullPath(wine))) yield return wine;
    }

    public static IEnumerable<string> AllPrefixes(IEnumerable<string>? libraries = null)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in libraries ?? LibraryRoots())
        {
            string[] folders;
            try { var data = Path.Combine(root, "steamapps", "compatdata"); folders = Directory.Exists(data) ? Directory.GetDirectories(data) : []; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var folder in folders)
            { var path = Path.Combine(folder, "pfx"); if (Directory.Exists(path) && result.Add(Path.GetFullPath(path))) yield return path; }
        }
        foreach (var path in Prefixes("rbr", [])) if (result.Add(Path.GetFullPath(path))) yield return path;
        var defaultWine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wine");
        if (Directory.Exists(defaultWine) && result.Add(defaultWine)) yield return defaultWine;
    }

    public static IEnumerable<string> UserDirectories(string prefix)
    {
        var users = Path.Combine(prefix, "drive_c", "users");
        string[] folders;
        try { folders = Directory.Exists(users) ? Directory.GetDirectories(users) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var folder in folders)
        {
            var name = Path.GetFileName(folder);
            if (name.Equals("Public", StringComparison.OrdinalIgnoreCase) || name.Equals("All Users", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Default", StringComparison.OrdinalIgnoreCase) || name.Equals("Default User", StringComparison.OrdinalIgnoreCase)) continue;
            yield return folder;
        }
    }

    public static IEnumerable<string> LocalAppData(string appId, IEnumerable<string>? libraries = null) =>
        Prefixes(appId, libraries).SelectMany(UserDirectories).Select(u => Path.Combine(u, "AppData", "Local")).Where(Directory.Exists);

    public static IEnumerable<string> Documents(string appId, IEnumerable<string>? libraries = null) =>
        Prefixes(appId, libraries).SelectMany(UserDirectories).SelectMany(u => new[] { Path.Combine(u, "Documents"), Path.Combine(u, "My Documents") }).Where(Directory.Exists).Distinct(StringComparer.Ordinal);

    /// <summary>A Windows path in the selected prefix, or an existing native absolute path.</summary>
    public static string? Resolve(string path, string prefix)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return null;
        path = path.Trim().Trim('"');
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
        {
            var drive = char.ToLowerInvariant(path[0]);
            var root = drive == 'c' ? Path.Combine(prefix, "drive_c") : Path.Combine(prefix, "dosdevices", drive + ":");
            if (!Directory.Exists(root)) return null;
            var absoluteRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(absoluteRoot, path[3..].Replace('\\', '/')));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return full.Equals(absoluteRoot, comparison) || full.StartsWith(absoluteRoot + Path.DirectorySeparatorChar, comparison) ? full : null;
        }
        return Path.IsPathRooted(path) ? Path.GetFullPath(path) : null;
    }
}
