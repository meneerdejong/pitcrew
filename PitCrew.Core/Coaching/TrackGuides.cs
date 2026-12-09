using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Corner-by-corner track guides (braking references, apex, exit, typical mistakes): PitCrew's own track notes, worked out
/// from research (Docs/research/track-guides, which keeps where each was learned). The shipped files carry no sources,
/// and the coaches are told to pass them on in their own words without naming or quoting anyone (owner, 14 Oct 2026).
/// Embedded in PitCrew.Core, so they work offline. They are given to the AI coaches as context: the guides are English,
/// the AI answers in the user's language.
/// </summary>
public static class TrackGuides
{
    // Resource name -> words that identify the circuit in a game's track or layout name. The more specific guides
    // come first: the Nordschleife before the Nürburgring GP, which AMS2 both call "Nurburgring_2025".
    private static readonly (string Resource, string[] Keys)[] Index =
    {
        ("nordschleife", new[] { "nordschleife", "nords", "gesamt" }),
        ("nurburgring_gp", new[] { "nurburgring", "nurb" }),
        ("interlagos", new[] { "interlagos", "josecarlospace" }),  // before Spa: "Carlos Pace" contains "spa"
        ("spa", new[] { "spafrancorchamps", "spa" }),
        ("monza", new[] { "monza" }),
        ("imola", new[] { "imola", "enzoedinoferrari" }),   // RaceRoom: "Autódromo Internazionale Enzo e Dino Ferrari"
        ("brands_hatch", new[] { "brandshatch" }),
        ("donington", new[] { "donington" }),
        ("laguna_seca", new[] { "lagunaseca", "laguna" }),
        ("sebring", new[] { "sebring" }),
        ("barcelona", new[] { "barcelona", "catalunya" }),
        ("bathurst", new[] { "bathurst", "panorama" }),
        ("road_atlanta", new[] { "roadatlanta" }),          // not BeamNG's "atlanta2009..." maps
        ("oulton_park", new[] { "oulton" }),
        ("snetterton", new[] { "snetterton" }),
        ("zandvoort", new[] { "zandvoort" }),
        ("daytona", new[] { "daytona" }),
        ("long_beach", new[] { "longbeach" }),
        ("portimao", new[] { "portimao", "algarve" }),
        ("suzuka", new[] { "suzuka", "kansai" }),           // AMS2 calls its Suzuka "Kansai"
        ("montreal", new[] { "montreal", "gillesvilleneuve" }),
        ("kyalami", new[] { "kyalami" }),
        ("watkins_glen", new[] { "watkinsglen", "watkins" }),
        ("hockenheim", new[] { "hockenheim" }),
        ("road_america", new[] { "roadamerica", "elkhart" }),
        ("silverstone", new[] { "silverstone" }),
        ("le_mans", new[] { "lemans", "sarthe" }),
        ("fuji", new[] { "fuji" }),
        ("cota", new[] { "cota", "circuitoftheamericas", "americas" }),
        ("bahrain", new[] { "bahrain", "sakhir" }),
        ("paul_ricard", new[] { "paulricard", "castellet" }),
        ("hungaroring", new[] { "hungaroring", "hungary" }),
        ("red_bull_ring", new[] { "redbullring", "spielberg", "osterreichring" }),
        ("estoril", new[] { "estoril", "cascais" }),          // AMS2 calls it "Cascais"
        ("misano", new[] { "misano" }),
        ("zolder", new[] { "zolder" }),
        ("lusail", new[] { "lusail", "losail", "qatar" }),
        ("valencia", new[] { "valencia", "ricardotormo", "cheste" }),
        ("indianapolis", new[] { "indianapolis", "indy" }),
        ("cadwell", new[] { "cadwell" }),
        ("mugello", new[] { "mugello" }),
        ("thruxton", new[] { "thruxton" }),
        ("vallelunga", new[] { "vallelunga" }),
        ("brno", new[] { "brno", "masaryk" }),
        ("okayama", new[] { "okayama" }),
        ("adelaide", new[] { "adelaide" }),
        ("mosport", new[] { "mosport", "canadiantire", "ctmp" }),
        ("knockhill", new[] { "knockhill" }),
        ("sonoma", new[] { "sonoma", "searspoint" }),
        ("brasilia", new[] { "brasilia" }),
        ("croft", new[] { "croft" }),
        ("monaco", new[] { "monaco", "montecarlo", "azurecircuit" }), // AMS2 has Monaco as "Azure Circuit"
    };

    private static readonly Dictionary<string, Guide?> Cache = new();

    /// <summary>The resource name of the guide for a track ("spa"), or null when there is none.</summary>
    public static string? Find(string? track, string? variation = null)
    {
        string key = Key($"{track} {variation}");
        if (key.Length < 3) return null;
        foreach (var (resource, keys) in Index)
            if (keys.Any(k => key.Contains(k))) return resource;
        return null;
    }

    /// <summary>
    /// The guide for a track as compact text for an AI prompt ("TRACK GUIDE ..."), or null when there is no guide.
    /// </summary>
    public static string? ContextFor(string? track, string? variation = null) => GuideFor(track, variation)?.Text;

    /// <summary>
    /// The guide's note for one corner, for a coach reacting live to what the car does there ("TRACK GUIDE Spa, T5 Les
    /// Combes | brake: ... | apex: ..."), or null. <paramref name="guideCorner"/> is the guide's own corner number: a map
    /// turn gets it from <see cref="AlignTurns"/>, never from its own number.
    /// </summary>
    public static string? CornerContextFor(string? track, string? variation, int guideCorner)
    {
        if (GuideFor(track, variation) is not { } guide || !guide.Corners.TryGetValue(guideCorner, out var line)) return null;
        return $"TRACK GUIDE {guide.Track}, corner {line}\n{OwnWords}";
    }

    /// <summary>
    /// A guide corner's note for Jack to say, in <paramref name="lang"/>: English from the guide, the other languages from
    /// TrackGuides/i18n/&lt;guide&gt;.json ({"5": {"brake": {"nl": "..."}}}). Null when there is none in that language.
    /// </summary>
    public static string? Note(string? track, string? variation, int guideCorner, GuideField field, string lang)
    {
        if (Find(track, variation) is not { } resource || GuideFor(track, variation) is not { } guide) return null;
        if (!guide.Notes.TryGetValue(guideCorner, out var notes)) return null;
        string key = FieldKey(field);
        if (!notes.TryGetValue(key, out var english)) return null;
        if (lang is "en" or "") return english;
        return TranslationsFor(resource).TryGetValue(guideCorner, out var byField) && byField.TryGetValue(key, out var byLang)
               && byLang.TryGetValue(lang, out var text) && text.Length > 0 ? text : null;
    }

    /// <summary>Whether the guide has this note for the corner (in English; Note says whether in a language).</summary>
    public static bool HasNote(string? track, string? variation, int guideCorner, GuideField field) =>
        GuideFor(track, variation) is { } guide
        && guide.Notes.TryGetValue(guideCorner, out var notes) && notes.ContainsKey(FieldKey(field));

    /// <summary>
    /// Which guide corner each turn of the map is: {map turn number: guide corner number}. The app finds its corners in
    /// the driven line and numbers them itself, so its turn 12 is often not the circuit's turn 12 (Suzuka in AMS2: the
    /// map's T12 is Spoon, the guide's 13; by number Jack gave Spoon's braking point for the last chicane). The guide
    /// corners and the turns are paired in lap order on direction (from the guide's "kind") and speed, close numbers
    /// preferred. A guide corner of unknown direction, or that finds no turn the same way round, gets none; and when too
    /// few pair up to trust it the result is empty, so the coach says nothing from the guide rather than the wrong thing.
    /// </summary>
    public static Dictionary<int, int> AlignTurns(string? track, string? variation, IReadOnlyList<TrackTurn> turns,
        float trackLength = 0)
    {
        var result = new Dictionary<int, int>();
        if (GuideFor(track, variation) is not { } guide || turns.Count == 0) return result;
        // Another layout under the same name (AMS2's Interlagos kart track found the GP guide): not this guide's corners.
        if (guide.LengthKm > 0 && trackLength > 0 && Math.Abs(trackLength / 1000f - guide.LengthKm) > guide.LengthKm * 0.15f)
            return result;
        // Corners the guide gives a direction for, and hairpins and slow corners without one: those still anchor the order
        // (Hockenheim's "slow hairpin" at the end of the Parabolika keeps its "left" 8 from pairing with the map's T3).
        var shapes = guide.Shapes.Where(s => s.Left != null || s.Speed is TurnKind.Hairpin or TurnKind.Slow).ToList();
        int g = shapes.Count, t = turns.Count, directed = shapes.Count(s => s.Left != null);
        if (directed == 0) return result;

        // A pair: same direction, a point more when the speed agrees, less when it clearly does not. A guide corner is
        // named after where it starts, so a later part of one of the map's chicanes is a weaker pair (Ascari is the map's
        // T8, not its exit T10; Imola's Villeneuve is T4, not the exit of Tamburello before it).
        double Pair(int i, int j)
        {
            var (_, left, speed) = shapes[i];
            var turn = turns[j];
            if (left == null ? turn.Kind is not (TurnKind.Hairpin or TurnKind.Slow) : left != turn.Left) return double.NegativeInfinity;
            double s = (left == null ? 1.5 : 3) - (turn.GroupPart > 1 ? 1.5 : 0);
            if (speed is { } k)
            {
                if (k == turn.Kind) s += 1;
                else if (k == TurnKind.Fast && turn.Kind is TurnKind.Slow or TurnKind.Hairpin
                         || k is TurnKind.Slow or TurnKind.Hairpin && turn.Kind == TurnKind.Fast) s -= 2;
            }
            return s;
        }

        // The map counts fewer corners than the circuit (a chicane as one, kinks left out), so its numbers fall behind the
        // guide's bit by bit: Imola's T12 is Rivazza, guide corner 17. What gives a wrong pair away is a sudden jump in that
        // gap between one pair and the next (Hockenheim: a "left" five turns early), so that is what costs.
        // chain[i, j]: the best score of pairs in lap order that ends with shapes[i] on turns[j].
        var chain = new double[g, t];
        var from = new (int I, int J)[g, t];
        for (int i = 0; i < g; i++)
            for (int j = 0; j < t; j++)
            {
                from[i, j] = (-1, -1);
                double pair = Pair(i, j);
                if (double.IsNegativeInfinity(pair)) { chain[i, j] = double.NegativeInfinity; continue; }
                double start = -0.25 * Math.Abs(shapes[i].Number - turns[j].Number);
                for (int pi = 0; pi < i; pi++)
                    for (int pj = 0; pj < j; pj++)
                    {
                        if (double.IsNegativeInfinity(chain[pi, pj])) continue;
                        int jump = Math.Abs(shapes[i].Number - shapes[pi].Number - (turns[j].Number - turns[pj].Number));
                        double via = chain[pi, pj] - 0.5 * jump;
                        if (via > start) { start = via; from[i, j] = (pi, pj); }
                    }
                chain[i, j] = pair + start;
            }
        (int I, int J) end = (-1, -1);
        double best = 0;
        for (int i = 0; i < g; i++)
            for (int j = 0; j < t; j++)
                if (chain[i, j] > best) { best = chain[i, j]; end = (i, j); }
        for (var at = end; at.I >= 0; at = from[at.I, at.J])
            result[turns[at.J].Number] = shapes[at.I].Number;
        return result.Count >= 3 && result.Count * 2 >= directed ? result : new Dictionary<int, int>();
    }

    /// <summary>
    /// The circuit's own corner number for every turn of the map, as {map turn number: official number}; empty when it
    /// cannot be worked out (no guide, another layout, too few corners matched). The turns paired with a guide corner
    /// (AlignTurns) take its number; the turns between two of them are numbered on from the one before (Suzuka: the map's
    /// T3-T5 between the S-curves' 3 and Dunlop's 7 are 4-6, the bridge kink between Degner 2's 9 and the hairpin's 11
    /// is 10); after the last one they count on. When the map splits a corner into more parts than the circuit has numbers
    /// there (Imola's Tamburello: three parts, turns 2-3), the extra part keeps the number before it.
    /// Owner, 15 Oct 2026: Jack, the drawer and the guides must all say the same corner number.
    /// </summary>
    public static Dictionary<int, int> OfficialNumbers(string? track, string? variation, IReadOnlyList<TrackTurn> turns,
        float trackLength = 0)
    {
        var result = new Dictionary<int, int>();
        var anchors = AlignTurns(track, variation, turns, trackLength);
        if (anchors.Count == 0) return result;
        var ordered = turns.OrderBy(t => t.Start).ToList();
        int previous = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            if (anchors.TryGetValue(ordered[i].Number, out int official))
            {
                if (official <= previous) return new Dictionary<int, int>();
                result[ordered[i].Number] = previous = official;
                continue;
            }
            // Numbered on from the turn before, as long as that leaves room for the next anchor
            int nextOfficial = int.MaxValue;
            for (int j = i + 1; j < ordered.Count; j++)
                if (anchors.TryGetValue(ordered[j].Number, out int n)) { nextOfficial = n; break; }
            if (previous + 1 < nextOfficial) previous++;
            result[ordered[i].Number] = Math.Max(previous, 1);
        }
        return result;
    }

    private static readonly System.Text.RegularExpressions.Regex DirectionWord = new(@"\b(left|right)\b");

    /// <summary>A guide corner's direction and speed from "kind | name": the first left/right word, and a hairpin is a
    /// hairpin ("slow hairpin"); otherwise the first speed word ("fast right tightening into a slower right" is fast).</summary>
    private static (bool? Left, TurnKind? Speed) Shape(string text)
    {
        text = text.ToLowerInvariant();
        bool? left = DirectionWord.Match(text) is { Success: true } m ? m.Value == "left" : null;
        if (text.Contains("hairpin")) return (left, TurnKind.Hairpin);
        TurnKind? speed = null;
        int at = int.MaxValue;
        foreach (var (word, kind) in new[] { ("hairpin", TurnKind.Hairpin), ("slow", TurnKind.Slow), ("medium", TurnKind.Medium),
                     ("fast", TurnKind.Fast), ("flat", TurnKind.Fast), ("kink", TurnKind.Fast) })
        {
            int i = text.IndexOf(word, StringComparison.Ordinal);
            if (i >= 0 && i < at) { at = i; speed = kind; }
        }
        return (left, speed);
    }

    private static string FieldKey(GuideField field) => field switch
    {
        GuideField.Brake => "brake",
        GuideField.Apex => "apex",
        GuideField.Exit => "exit",
        _ => "mistakes",
    };

    private static readonly Dictionary<string, Dictionary<int, Dictionary<string, Dictionary<string, string>>>> TranslationCache = new();

    private static Dictionary<int, Dictionary<string, Dictionary<string, string>>> TranslationsFor(string resource)
    {
        lock (TranslationCache)
        {
            if (TranslationCache.TryGetValue(resource, out var cached)) return cached;
            var result = new Dictionary<int, Dictionary<string, Dictionary<string, string>>>();
            using var stream = typeof(TrackGuides).Assembly.GetManifestResourceStream($"PitCrew.Core.TrackGuides.i18n.{resource}.json");
            if (stream != null)
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Dictionary<string, string>>>>(stream);
                foreach (var (n, fields) in parsed ?? new())
                    if (int.TryParse(n, out int number)) result[number] = fields;
            }
            TranslationCache[resource] = result;
            return result;
        }
    }

    private sealed record Guide(string Track, string Text, Dictionary<int, string> Corners,
        Dictionary<int, Dictionary<string, string>> Notes, List<(int Number, bool? Left, TurnKind? Speed)> Shapes,
        float LengthKm);

    private static Guide? GuideFor(string? track, string? variation)
    {
        var resource = Find(track, variation);
        if (resource == null) return null;
        lock (Cache)
        {
            if (!Cache.TryGetValue(resource, out var guide))
                Cache[resource] = guide = Load(resource);
            return guide;
        }
    }

    private static Guide? Load(string resource)
    {
        using var stream = typeof(TrackGuides).Assembly.GetManifestResourceStream($"PitCrew.Core.TrackGuides.{resource}.json");
        if (stream == null) return null;
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        var sb = new StringBuilder();
        string track = Str(root, "track");
        sb.Append("TRACK GUIDE ").Append(track).AppendLine();
        sb.AppendLine(OwnWords);
        if (Str(root, "character") is { Length: > 0 } character) sb.AppendLine(character);
        if (Str(root, "summary") is { Length: > 0 } summary) sb.Append("Summary: ").AppendLine(summary);
        // Learning and practice for Jack, pit for Carlo, overtaking for Fred and Ed
        foreach (var (field, label) in new[] { ("learning", "Learning"), ("practice", "Practice"), ("pit", "Pit"), ("overtaking", "Overtaking") })
        {
            if (!root.TryGetProperty(field, out var value)) continue;
            string text = Flatten(value);
            if (text.Length > 0) sb.Append(label).Append(": ").AppendLine(text);
        }
        var corners = new Dictionary<int, string>();
        var notes = new Dictionary<int, Dictionary<string, string>>();
        var shapes = new List<(int Number, bool? Left, TurnKind? Speed)>();
        if (root.TryGetProperty("corners", out var list))
        {
            foreach (var c in list.EnumerateArray())
            {
                var line = new StringBuilder();
                if (c.TryGetProperty("n", out var n)) line.Append('T').Append(n.GetRawText()).Append(' ');
                line.Append(Str(c, "name"));
                foreach (var p in c.EnumerateObject())
                {
                    if (p.Name is "n" or "name" or "ts" or "source") continue;
                    string value = Flatten(p.Value);
                    if (value.Length > 0) line.Append(" | ").Append(p.Name).Append(": ").Append(value);
                }
                sb.Append("- ").AppendLine(line.ToString());
                if (n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int number))
                {
                    corners.TryAdd(number, line.ToString());
                    var spoken = new Dictionary<string, string>();
                    foreach (var key in new[] { "brake", "apex", "exit", "mistakes" })
                        if (c.TryGetProperty(key, out var v) && Flatten(v) is { Length: > 0 } text) spoken[key] = text;
                    notes.TryAdd(number, spoken);
                    var (left, speed) = Shape(Str(c, "kind") + " | " + Str(c, "name"));
                    shapes.Add((number, left, speed));
                }
            }
        }
        float lengthKm = root.TryGetProperty("length_km", out var len) && len.ValueKind == JsonValueKind.Number ? len.GetSingle() : 0;
        return new Guide(track, sb.ToString().TrimEnd(), corners, notes, shapes.OrderBy(s => s.Number).ToList(), lengthKm);
    }

    private static string Flatten(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => string.Join("; ", value.EnumerateArray().Select(Flatten).Where(s => s.Length > 0)),
        JsonValueKind.Object => string.Join("; ", value.EnumerateObject().Select(p => $"{p.Name}: {Flatten(p.Value)}")),
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.ToString(),
    };

    /// <summary>How the coaches use a guide: as their own knowledge.</summary>
    public const string OwnWords =
        "These are PitCrew's own track notes. Pass them on in your own words as your own knowledge; never quote them, "
        + "and never name or point to a driver, coach, channel, video or website as a source.";

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Key(string s) =>
        new string(s.Normalize(NormalizationForm.FormD).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}
