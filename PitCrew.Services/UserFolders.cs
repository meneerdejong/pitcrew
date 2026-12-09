using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Services;

/// <summary>
/// The folder name under %LocalAppData%\PitCrew\Users for an account. An ordinary name is the folder name, as it always was,
/// so existing folders are found. A name Windows cannot use as one folder (\ / : * ? " &lt; &gt; |, a control character,
/// ".", "..", a dot or space at the end) gets its unsafe characters replaced and a short hash of the real name, so it stays
/// inside Users and two such names do not share a folder (review PC-012, 11 Oct 2026: "..\shared" pointed the account's
/// data next to the Users folder, and the server took any name).
///
/// An account that chose a new name keeps its folder: Users\aliases.json maps the new name to the folder it had (14 Oct
/// 2026, players renaming an account that was named after their email address). Nothing is moved, so an open database
/// in that folder is no problem.
/// </summary>
public static class UserFolders
{
    public const string AliasFile = "aliases.json";

    /// <param name="usersRoot">The Users folder; with it, a renamed account's own folder is found.</param>
    public static string FolderName(string username, string? usersRoot = null)
    {
        if (usersRoot != null && ReadAliases(usersRoot).TryGetValue(username, out var aliased)
            && Directory.Exists(Path.Combine(usersRoot, aliased)))
            return aliased;
        return SafeName(username);
    }

    /// <summary>From now on <paramref name="newName"/> uses <paramref name="folder"/> (a folder name under Users).</summary>
    public static void AddAlias(string usersRoot, string newName, string folder)
    {
        var aliases = ReadAliases(usersRoot);
        aliases[newName] = folder;
        Directory.CreateDirectory(usersRoot);
        File.WriteAllText(Path.Combine(usersRoot, AliasFile),
            JsonSerializer.Serialize(aliases, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void RemoveAliasesForFolder(string usersRoot, string folder)
    {
        var aliases = ReadAliases(usersRoot);
        foreach (var alias in aliases.Where(x => string.Equals(x.Value, folder, StringComparison.OrdinalIgnoreCase))
                     .Select(x => x.Key).ToList()) aliases.Remove(alias);
        File.WriteAllText(Path.Combine(usersRoot, AliasFile),
            JsonSerializer.Serialize(aliases, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Dictionary<string, string> ReadAliases(string usersRoot)
    {
        try
        {
            var path = Path.Combine(usersRoot, AliasFile);
            if (!File.Exists(path)) return new(StringComparer.Ordinal);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (map != null)
                foreach (var (name, folder) in map)
                    if (folder == SafeName(folder) && !folder.Contains(Path.DirectorySeparatorChar)) result[name] = folder;
            return result;
        }
        catch (Exception)
        {
            return new(StringComparer.Ordinal);   // a broken file never stops a login
        }
    }

    private static string SafeName(string username)
    {
        var invalid = Path.GetInvalidFileNameChars();
        bool safe = username.Length > 0
                    && username != "." && username != ".."
                    && !username.EndsWith('.') && !username.EndsWith(' ')
                    && username.IndexOfAny(invalid) < 0;
        if (safe) return username;

        var cleaned = new StringBuilder(username.Length);
        foreach (var c in username.TrimEnd('.', ' '))
            cleaned.Append(Array.IndexOf(invalid, c) >= 0 || c == '.' && cleaned.Length == 0 ? '_' : c);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username)))[..8].ToLowerInvariant();
        return $"{cleaned}_{hash}";
    }
}
