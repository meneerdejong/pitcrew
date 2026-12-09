using System.Text.Json;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// The names Assetto Corsa itself shows for a car and a track: "name" in content\cars\&lt;id&gt;\ui\ui_car.json and in
/// content\tracks\&lt;id&gt;\ui\[&lt;layout&gt;\]ui_track.json. Shared memory only gives the folder names, and Fred said those
/// ("tatuusfa1", "doningtonpark2018"). Read once per id; null when the game folder or the file is missing (a car of a server
/// that is not installed, a replay on another PC): <see cref="Coaching.SpokenNames"/> then makes the id readable.
/// </summary>
public static class AcContentNames
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, string?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex NameField = new("\"name\"\\s*:\\s*\"((?:[^\"\\\\\\r\\n]|\\\\.)*)\"", RegexOptions.CultureInvariant);
    private static string? _gameFolder;
    private static bool _searched;

    /// <summary>The Assetto Corsa folder (with acs.exe), found through Steam on first use. Tests set their own.</summary>
    public static string? GameFolder
    {
        get
        {
            lock (Lock)
            {
                if (!_searched)
                {
                    _searched = true;
                    try
                    {
                        _gameFolder = SteamLibrary.GameFolders(@"steamapps\common\assettocorsa")
                            .FirstOrDefault(d => File.Exists(Path.Combine(d, "acs.exe")));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _gameFolder = null; }
                }
                return _gameFolder;
            }
        }
        set { lock (Lock) { _gameFolder = value; _searched = true; Cache.Clear(); } }
    }

    public static string? Car(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Read("car|" + id, "content", "cars", id, "ui", "ui_car.json");

    public static string? Track(string? id, string? layout)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!string.IsNullOrWhiteSpace(layout)
            && Read($"track|{id}|{layout}", "content", "tracks", id, "ui", layout, "ui_track.json") is { } named)
            return named;
        return Read("track|" + id, "content", "tracks", id, "ui", "ui_track.json");
    }

    private static string? Read(string key, params string[] parts)
    {
        var game = GameFolder;
        if (game == null) return null;
        lock (Lock)
        {
            if (Cache.TryGetValue(key, out var known)) return known;
        }
        string? name = null;
        // A folder name that is no path: the id is said
        try { name = NameIn(Path.Combine(new[] { game }.Concat(parts).ToArray())); }
        catch (ArgumentException) { }
        lock (Lock) { Cache[key] = name; }
        return name;
    }

    /// <summary>"name" of one ui_car.json or ui_track.json; null when the file is missing, unreadable or has none.</summary>
    public static string? NameIn(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            string? name = null;
            try
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip,
                });
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("name", out var value)
                    && value.ValueKind == JsonValueKind.String)
                    name = value.GetString();
            }
            catch (JsonException)
            {
                // Kunos' own files are not valid JSON either (a tab inside the description of tatuusfa1): the name alone
                var m = NameField.Match(text);
                if (m.Success) name = m.Groups[1].Value.Replace("\\\"", "\"");
            }
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        // A file that cannot be read: the id is said
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
