using System.Text.Json;
using System.Text.Json.Nodes;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The player's own Reference folder (%LOCALAPPDATA%\PitCrew\Reference) as a place to keep what the server hands out of
/// the night's work (12 November 2026): per car and track the reference lap and the lap the car's limits allow, and what
/// every car holds. The night makes these on the owner's game PC, where that folder is a link into the archive itself; every
/// other player gets them from the server (/api/reference/lap, /api/reference/car-limits) and they are put here, in the
/// same layout the night uses, so the coaches read them the same way on every PC:
///
///     laps\index.json                               the list of reference laps
///     laps\&lt;game&gt;\&lt;track&gt;\&lt;layout&gt;\&lt;car&gt;.json        a reference lap
///     ideal\&lt;game&gt;\&lt;track&gt;\&lt;layout&gt;\&lt;car&gt;.json       the lap the car's limits allow on it
///     combined\&lt;game&gt;\&lt;track&gt;\&lt;layout&gt;\&lt;car&gt;.json    the lap made of every driver's fastest corners
///     car-limits.json                               what every car holds
///
///     track-limits\index.json                       the list of layouts with track limits
///     track-limits\&lt;game&gt;\&lt;track&gt;\&lt;layout&gt;.json   where the game takes the lap (<see cref="TrackVerdicts"/>)
///
/// Track limits come from the server as one file (/api/reference/track-limits, 4 December 2026) and are written out here
/// in the layout the night uses (<see cref="StoreTrackLimits"/>).
///
/// A folder that is a link is never written: there the night is the writer. A file name comes from the server and is
/// checked before anything is written: a relative .json path of plain names, inside the folder.
/// </summary>
public static class ReferenceFiles
{
    /// <summary>A file this fresh is not asked for again: the night makes new ones once a day.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromHours(20);

    public const long MaxLapBytes = 2 * 1024 * 1024;
    public const long MaxLimitsBytes = 8 * 1024 * 1024;

    /// <summary>The folder is a link to somewhere else (a junction to the archive): the night writes there, the app only reads.</summary>
    public static bool IsLinked(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return true; }   // not sure: do not write
    }

    /// <summary>"Game/Track/Layout/Car.json" as the night names a lap: relative, plain names, a .json.</summary>
    public static bool SafeRelative(string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || file.Length > 400 || !file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = file.Replace('\\', '/').Split('/');
        if (parts.Length is < 1 or > 6) return false;
        foreach (var part in parts)
            if (part.Length == 0 || part is "." or ".." || part.Trim() != part || part.EndsWith('.') && part != parts[^1]
                || part.IndexOfAny(NotInAName) >= 0 || part.Any(char.IsControl))
                return false;
        return true;
    }

    // The same on every system: what Windows does not allow in a file name is refused on Linux too (the night writes on Windows)
    private static readonly char[] NotInAName = { '<', '>', ':', '"', '|', '?', '*', '\\', '/' };

    /// <summary>The reference lap under this name is here and was written less than <see cref="FreshFor"/> ago.</summary>
    public static bool Fresh(string folder, string file, DateTime nowUtc)
    {
        if (!SafeRelative(file)) return false;
        try
        {
            var path = Path.Combine(folder, "laps", file.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(path) && nowUtc - File.GetLastWriteTimeUtc(path) < FreshFor;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Keeps the server's answer of /api/reference/lap: the lap, the ideal lap and the lap of the fastest corners when there
    /// is one (an old one goes when there is none any more), and the lap's line in the index. False when the answer holds no lap that can be kept, or
    /// the folder is not the app's to write.
    /// </summary>
    public static bool Store(string folder, JsonElement answer)
    {
        if (IsLinked(folder) || answer.ValueKind != JsonValueKind.Object
            || !answer.TryGetProperty("entry", out var entry) || entry.ValueKind != JsonValueKind.Object
            || !answer.TryGetProperty("lap", out var lap) || lap.ValueKind != JsonValueKind.Object
            || !lap.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array || points.GetArrayLength() < 50)
            return false;
        string Text(string key) => entry.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string file = Text("file").Replace('\\', '/');
        if (!SafeRelative(file) || Text("track").Length == 0 || Text("car").Length == 0) return false;
        string relative = file.Replace('/', Path.DirectorySeparatorChar);
        string lapPath = Path.Combine(folder, "laps", relative), idealPath = Path.Combine(folder, "ideal", relative);
        string combinedPath = Path.Combine(folder, "combined", relative);
        if (!Inside(folder, lapPath) || !Inside(folder, idealPath) || !Inside(folder, combinedPath)) return false;
        string lapText = lap.GetRawText();
        if (lapText.Length > MaxLapBytes) return false;
        try
        {
            WriteWhole(lapPath, lapText);
            // The laps that belong to it, each under the same name: kept when the server sent one, and an old one goes
            // when it sent none (the night no longer has it)
            foreach (var (key, path) in new[] { ("ideal", idealPath), ("combined", combinedPath) })
            {
                if (answer.TryGetProperty(key, out var extra) && extra.ValueKind == JsonValueKind.Object && extra.GetRawText() is { Length: <= (int)MaxLapBytes } text)
                    WriteWhole(path, text);
                else if (File.Exists(path)) File.Delete(path);
            }
            MergeIndex(Path.Combine(folder, "laps", "index.json"), entry, file);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    /// <summary>Keeps the server's car-limits.json when it is one (an object with cars in it). False otherwise.</summary>
    public static bool StoreCarLimits(string folder, string json)
    {
        if (IsLinked(folder) || json.Length is < 20 or > (int)MaxLimitsBytes) return false;
        try
        {
            using (var doc = JsonDocument.Parse(json))
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("cars", out var cars)
                    || cars.ValueKind != JsonValueKind.Array || cars.GetArrayLength() == 0) return false;
            WriteWhole(Path.Combine(folder, "car-limits.json"), json);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    /// <summary>car-limits.json is missing or older than <see cref="FreshFor"/>.</summary>
    public static bool CarLimitsDue(string folder, DateTime nowUtc) => Due(Path.Combine(folder, "car-limits.json"), nowUtc);

    /// <summary>track-limits\index.json is missing or older than <see cref="FreshFor"/>.</summary>
    public static bool TrackLimitsDue(string folder, DateTime nowUtc) => Due(Path.Combine(folder, "track-limits", "index.json"), nowUtc);

    private static bool Due(string path, DateTime nowUtc)
    {
        try { return !File.Exists(path) || nowUtc - File.GetLastWriteTimeUtc(path) >= FreshFor; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Keeps the server's track-limits.json ({"layouts": [{game, track, variation, file, data}]}): every layout's data under
    /// track-limits\&lt;file&gt;, and track-limits\index.json listing them, written last so a reader never finds a list of
    /// files that are not there yet. A layout with an unsafe name or no data is left out. False when the answer is not one,
    /// or the folder is not the app's to write.
    /// </summary>
    public static bool StoreTrackLimits(string folder, string json)
    {
        if (IsLinked(folder) || json.Length is < 20 or > (int)MaxLimitsBytes) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("layouts", out var layouts)
                || layouts.ValueKind != JsonValueKind.Array) return false;
            string baseFolder = Path.Combine(folder, "track-limits");
            var index = new JsonArray();
            foreach (var e in layouts.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
                string S(string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                string file = S("file").Replace('\\', '/');
                if (!SafeRelative(file) || S("track").Length == 0) continue;
                string path = Path.Combine(baseFolder, file.Replace('/', Path.DirectorySeparatorChar));
                if (!Inside(baseFolder, path) || data.GetRawText() is not { Length: <= (int)MaxLapBytes } text) continue;
                WriteWhole(path, text);
                index.Add(new JsonObject { ["game"] = S("game"), ["track"] = S("track"), ["variation"] = S("variation"), ["file"] = file });
            }
            if (index.Count == 0) return false;
            WriteWhole(Path.Combine(baseFolder, "index.json"), new JsonObject { ["version"] = 1, ["layouts"] = index }.ToJsonString());
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private static bool Inside(string folder, string path)
    {
        string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>First all of it beside the file, then in its place: a reader never sees half a file.</summary>
    private static void WriteWhole(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The lap's line in laps\index.json: put in the place of the line for the same game, track, layout and car, or added.</summary>
    private static void MergeIndex(string indexPath, JsonElement entry, string file)
    {
        JsonArray laps = new();
        if (File.Exists(indexPath))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(indexPath)) is JsonObject old && old["laps"] is JsonArray known)
                {
                    old.Remove("laps");
                    laps = known;
                }
            }
            catch (JsonException) { /* an index that does not read is started again */ }
        }
        static string Of(JsonNode? node, string key) =>
            node is JsonObject o && o[key] is JsonValue v && v.TryGetValue(out string? s) ? (s ?? "").Trim() : "";
        string Mine(string key) => entry.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        for (int i = laps.Count - 1; i >= 0; i--)
            if (string.Equals(Of(laps[i], "game"), Mine("game"), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Of(laps[i], "track"), Mine("track"), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Of(laps[i], "variation"), Mine("variation"), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Of(laps[i], "car"), Mine("car"), StringComparison.OrdinalIgnoreCase))
                laps.RemoveAt(i);
        var line = JsonNode.Parse(entry.GetRawText())!.AsObject();
        line["file"] = file;
        laps.Add(line);
        WriteWhole(indexPath, new JsonObject { ["laps"] = laps }.ToJsonString());
    }
}
