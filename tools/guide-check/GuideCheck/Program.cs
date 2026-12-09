using System.Text.Json;
using PitCrewSharp.Core.Coaching;

// Every embedded guide: its own name and each game track name it lists must find it, and it must give prompt text.
var asm = typeof(TrackGuides).Assembly;
const string Prefix = "PitCrew.Core.TrackGuides.";
var resources = asm.GetManifestResourceNames().Where(n => n.StartsWith(Prefix) && !n.StartsWith(Prefix + "i18n.")).OrderBy(n => n).ToList();
int failures = 0, checks = 0;
void Fail(string msg) { failures++; Console.WriteLine("FAIL " + msg); }

foreach (var res in resources)
{
    string name = res[Prefix.Length..^".json".Length];
    using var doc = JsonDocument.Parse(asm.GetManifestResourceStream(res)!);
    var names = new List<string> { name.Replace('_', ' '), doc.RootElement.GetProperty("track").GetString()! };
    if (doc.RootElement.TryGetProperty("games", out var games))
        foreach (var g in games.EnumerateObject())
            names.AddRange(g.Value.EnumerateArray().Select(v => v.GetString()!));
    foreach (var track in names.Distinct())
    {
        checks++;
        var found = TrackGuides.Find(track);
        if (found != name) Fail($"{name}: \"{track}\" finds {found ?? "nothing"}");
    }
    checks++;
    var text = TrackGuides.ContextFor(name.Replace('_', ' '));
    if (string.IsNullOrWhiteSpace(text) || !text.StartsWith("TRACK GUIDE")) Fail($"{name}: no prompt text");

    // Every corner note Jack can say must exist in every app language (i18n/<guide>.json).
    foreach (var c in doc.RootElement.GetProperty("corners").EnumerateArray())
    {
        if (!c.TryGetProperty("n", out var n) || n.ValueKind != JsonValueKind.Number) continue;
        foreach (var field in Enum.GetValues<GuideField>())
        {
            if (!TrackGuides.HasNote(name.Replace('_', ' '), null, n.GetInt32(), field)) continue;
            foreach (var lang in new[] { "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" })
            {
                checks++;
                if (TrackGuides.Note(name.Replace('_', ' '), null, n.GetInt32(), field, lang) == null)
                    Fail($"{name}: T{n} {field} has no {lang} text");
            }

        }
    }
}

// Tracks without a guide must not pick one up through a short key.
foreach (var track in new[] { "Goiania", "Interlagos Kart", "Dakota", "Tsukuba", "Jerez", "Kansas", "Ibarra" })
{
    checks++;
    var found = TrackGuides.Find(track);
    if (found != null && !(track == "Interlagos Kart" && found == "interlagos")) Fail($"\"{track}\" finds {found}");
}

// The map numbers its own turns; AlignTurns must find the guide's corner for them. Maps as the app built them from real
// AMS2 drives (direction, kind, chicane part), checked by hand against the circuits.
void Align(string track, string dirs, string kinds, string parts, string expected)
{
    var turns = dirs.Select((d, i) => new TrackTurn
    {
        Number = i + 1, Left = d == 'L',
        Kind = kinds[i] switch { 'H' => TurnKind.Hairpin, 'S' => TurnKind.Slow, 'F' => TurnKind.Fast, _ => TurnKind.Medium },
        GroupPart = parts[i] - '0',
    }).ToList();
    var got = TrackGuides.AlignTurns(track, null, turns);
    string text = string.Join(" ", got.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
    checks++;
    if (text != expected) Fail($"align {track}: {text} (expected {expected})");
}
Align("Kansai", "RLRLRLRRRLRLLRLR", "MFMMMMFMFHMSFSSM", "0123120012000123", "1=1 2=3 6=7 7=8 8=9 10=11 12=13 13=15 14=16");
Align("Imola", "LRLLRLLRLRLL", "MMMMMSMSMSSS", "123120012120", "1=2 4=4 6=7 7=9 8=11 10=14 12=17");
Align("Monza", "RLRLRRRLRLR", "SSFSSMMMMFM", "12012001230", "1=1 3=3 4=4 6=6 7=7 8=8 11=11");

// Optional: a file of "track|variation" lines (e.g. from the local database) - prints which guide each one gets.
if (args.Length > 0)
    foreach (var line in File.ReadLines(args[0]).Where(l => l.Trim().Length > 0))
    {
        var parts = line.Split('|');
        Console.WriteLine($"{line,-50} -> {TrackGuides.Find(parts[0], parts.Length > 1 ? parts[1] : null) ?? "-"}");
    }

Console.WriteLine($"{resources.Count} guides, {checks} checks, {failures} failures");
return failures == 0 ? 0 : 1;
