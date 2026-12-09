using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// A few pieces of history per circuit, in every language, for Fred and Ed to tell when nothing happens in the race (the
/// owner, 18 October 2026). PitCrew's own short sentences, embedded (Coaching/TrackHistory/track_history.json), so they work
/// offline. A circuit is found the way the track guides find theirs (<see cref="TrackGuides.Find"/>); circuits without a guide
/// (most of AMS2's Brazilian tracks) carry their own name words in the file. A language without a sentence gets nothing: Fred
/// does not switch to English in the middle of a German broadcast.
/// </summary>
public static class TrackHistory
{
    private sealed record Entry(string[] Keys, List<Dictionary<string, string>> Facts);

    private static Dictionary<string, Entry>? _entries;
    private static readonly object Gate = new();

    /// <summary>The history sentences for a track in a language ("en", "nl", ...), or none.</summary>
    public static IReadOnlyList<string> Facts(string? track, string? variation, string lang)
    {
        var entries = Load();
        string? id = TrackGuides.Find(track, variation);
        if (id == null || !entries.ContainsKey(id))
        {
            string key = Key($"{track} {variation}");
            id = key.Length < 3 ? null : entries.FirstOrDefault(e => e.Value.Keys.Any(k => key.Contains(k))).Key;
        }
        if (id == null || !entries.TryGetValue(id, out var entry)) return Array.Empty<string>();
        string code = lang.Split('-')[0].ToLowerInvariant();
        return entry.Facts.Select(f => f.TryGetValue(code, out var text) ? text : null)
            .Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text!).ToList();
    }

    /// <summary>Every circuit in the file, for the tests: id, name words, and the facts per language.</summary>
    public static IEnumerable<(string Id, IReadOnlyList<Dictionary<string, string>> Facts)> All() =>
        Load().Select(e => (e.Key, (IReadOnlyList<Dictionary<string, string>>)e.Value.Facts));

    private static Dictionary<string, Entry> Load()
    {
        lock (Gate)
        {
            if (_entries != null) return _entries;
            var result = new Dictionary<string, Entry>();
            try
            {
                using var stream = typeof(TrackHistory).Assembly.GetManifestResourceStream("PitCrew.Core.TrackHistory.json");
                if (stream != null)
                {
                    using var doc = JsonDocument.Parse(stream);
                    foreach (var track in doc.RootElement.GetProperty("tracks").EnumerateObject())
                    {
                        var keys = track.Value.TryGetProperty("keys", out var k)
                            ? k.EnumerateArray().Select(x => Key(x.GetString() ?? "")).Where(x => x.Length >= 3).ToArray()
                            : Array.Empty<string>();
                        var facts = track.Value.GetProperty("facts").EnumerateArray()
                            .Select(f => f.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? ""))
                            .ToList();
                        result[track.Name] = new Entry(keys, facts);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[TrackHistory] {ex.Message}");
            }
            return _entries = result;
        }
    }

    /// <summary>Letters and digits only, lower case, accents off: "Santa Cruz do Sul" → "santacruzdosul".</summary>
    private static string Key(string text)
    {
        var sb = new StringBuilder();
        foreach (char c in text.Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c) && c < 128) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}
