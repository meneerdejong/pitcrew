using System.Reflection;
using System.Text.Json;

namespace PitCrewSharp.Services.VoiceLab;

/// <summary>One line to record: its id is also the file name of the take (<c>{Id}.wav</c>).</summary>
public sealed record VoiceLabLine(string Id, string Coach, char Part, string Text);

/// <summary>
/// The lines a player reads in the Voice Lab, made from the coaches' own texts in the chosen language, so a voice learns
/// the words PitCrew says. The same ids as Docs/opnames/maak_opnamelijst.py (29 October 2026), so takes recorded with
/// tools/voice-recorder fit.
///
/// Part A: short fixed lines (countdown, spotter, calls). Part B: the other fixed lines, per coach. Part C: numbers,
/// times and positions written out as PitCrew says them. Lines with a {0} are left out: the trained voice says those.
/// <see cref="ForRecording"/> mixes them, so the first hundreds of takes already hold every coach and both parts.
/// </summary>
public static class VoiceLabLines
{
    public static readonly string[] Coaches = { "Fred", "Jack", "Carlo" };
    private const int ShortWords = 6;

    /// <summary>All lines in id order (A, B, C), as the training list.</summary>
    public static List<VoiceLabLine> Build(string lang)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
            Assembly.GetExecutingAssembly().GetManifestResourceNames().First(n => n.EndsWith("coaching_responses.json")))!;
        using var doc = JsonDocument.Parse(stream);
        return Build(doc.RootElement, lang);
    }

    /// <summary>The recording list of a language project, kept in it: <c>id|coach|part|text</c> per line.</summary>
    public const string ListFile = "recording_list.csv";

    /// <summary>
    /// The lines of a project. The ids of <see cref="Build"/> are numbers in the order of all coach lines, so any change to
    /// the lines in an update moved them: on 30 October 2026, 14 of the owner's first 45 takes had another line's text after
    /// an update of the same morning, and a voice trains on what the text says. So a project keeps the list it started with
    /// (<see cref="ListFile"/>), and lines that came with an update are added after it, numbered on. Lines an update took
    /// out stay: their takes are still good speech. A project without takes simply takes the lines of now.
    /// </summary>
    public static List<VoiceLabLine> ForProject(string projectDir, string lang) => ForProject(projectDir, Build(lang));

    public static List<VoiceLabLine> ForProject(string projectDir, List<VoiceLabLine> now)
    {
        var path = Path.Combine(projectDir, ListFile);
        var takesDir = Path.Combine(projectDir, "takes");
        bool hasTakes = Directory.Exists(takesDir) && Directory.EnumerateFiles(takesDir, "*.wav").Any();
        var kept = hasTakes ? ReadList(path) : null;
        if (kept == null)
        {
            WriteProjectList(path, now);
            return now;
        }
        var texts = kept.Select(l => l.Text).ToHashSet(StringComparer.Ordinal);
        var added = now.Where(l => !texts.Contains(l.Text)).ToList();
        if (added.Count == 0) return kept;
        // Numbered on after the highest number of its part
        var next = kept.GroupBy(l => l.Part).ToDictionary(g => g.Key, g => g.Max(l => Number(l.Id)));
        var lang = kept[0].Id.Split('_')[0];
        foreach (var line in added)
        {
            var n = next[line.Part] = next.GetValueOrDefault(line.Part) + 1;
            var who = line.Part == 'C' ? "getal" : line.Coach.ToLowerInvariant();
            kept.Add(line with { Id = $"{lang}_{line.Part}_{who}_{n:0000}" });
        }
        // In id order again (A, B, C), as the training list
        kept = kept.OrderBy(l => l.Part).ThenBy(l => Number(l.Id)).ToList();
        WriteProjectList(path, kept);
        return kept;
    }

    private static int Number(string id) => int.TryParse(id[(id.LastIndexOf('_') + 1)..], out var n) ? n : 0;

    private static List<VoiceLabLine>? ReadList(string path)
    {
        if (!File.Exists(path)) return null;
        var lines = new List<VoiceLabLine>();
        foreach (var row in File.ReadAllLines(path))
        {
            var p = row.Split('|', 4);
            if (p.Length == 4 && p[2].Length == 1) lines.Add(new VoiceLabLine(p[0], p[1], p[2][0], p[3]));
        }
        return lines.Count > 0 ? lines : null;
    }

    public static void WriteProjectList(string path, IEnumerable<VoiceLabLine> lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines.Select(l => $"{l.Id}|{l.Coach}|{l.Part}|{l.Text}"), new System.Text.UTF8Encoding(false));
    }

    public static List<VoiceLabLine> Build(JsonElement root, string lang)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var shortLines = new List<(string Coach, string Text)>();
        var rest = new List<(string Coach, string Text)>();
        if (root.TryGetProperty(lang, out var language))
        {
            foreach (var coach in Coaches)
            {
                if (!language.TryGetProperty(coach, out var triggers)) continue;
                foreach (var trigger in triggers.EnumerateObject())
                {
                    foreach (var variant in trigger.Value.EnumerateArray())
                    {
                        var text = string.Join(' ', (variant.GetString() ?? "").Split((char[]?)null,
                            StringSplitOptions.RemoveEmptyEntries));
                        if (text.Length == 0 || text.Contains('{') || !seen.Add(text)) continue;
                        var isShort = trigger.Name.StartsWith("spot_", StringComparison.Ordinal)
                                      || trigger.Name.StartsWith("cc_cue_", StringComparison.Ordinal)
                                      || text.Split(' ').Length <= ShortWords;
                        (isShort ? shortLines : rest).Add((coach, text));
                    }
                }
            }
        }
        var lines = new List<VoiceLabLine>();
        lines.AddRange(shortLines.Select((l, i) => new VoiceLabLine($"{lang}_A_{l.Coach.ToLowerInvariant()}_{i + 1:0000}", l.Coach, 'A', l.Text)));
        lines.AddRange(rest.Select((l, i) => new VoiceLabLine($"{lang}_B_{l.Coach.ToLowerInvariant()}_{i + 1:0000}", l.Coach, 'B', l.Text)));
        var numbers = VoiceLabNumbers.For(lang);
        lines.AddRange(numbers.Select((t, i) => new VoiceLabLine($"{lang}_C_getal_{i + 1:0000}", "Carlo", 'C', t)));
        return lines;
    }

    /// <summary>
    /// The order to read them in: a few numbers first (easy to warm up with), then the coaches and the short and long
    /// lines taking turns, so a voice trained on the first few hundred takes has heard all of it.
    /// </summary>
    public static List<VoiceLabLine> ForRecording(IReadOnlyList<VoiceLabLine> lines)
    {
        var queues = lines.Where(l => l.Part != 'C').GroupBy(l => (l.Coach, l.Part))
            .Select(g => new Queue<VoiceLabLine>(g)).ToList();
        var numbers = new Queue<VoiceLabLine>(lines.Where(l => l.Part == 'C'));
        var order = new List<VoiceLabLine>();
        for (var i = 0; i < 4 && numbers.Count > 0; i++) order.Add(numbers.Dequeue());
        // Each round takes from every queue in proportion to its size, so a small one does not run dry early.
        var total = Math.Max(1, queues.Sum(q => q.Count));
        var weights = queues.Select(q => q.Count / (double)total).ToArray();
        var credit = new double[queues.Count];
        while (queues.Any(q => q.Count > 0))
        {
            for (var q = 0; q < queues.Count; q++)
            {
                credit[q] += weights[q] * 6;
                while (credit[q] >= 1 && queues[q].Count > 0)
                {
                    order.Add(queues[q].Dequeue());
                    credit[q] -= 1;
                }
            }
            if (numbers.Count > 0 && order.Count % 40 < 6) order.Add(numbers.Dequeue());
        }
        order.AddRange(numbers);
        return order;
    }

    /// <summary>The training list: <c>id|text</c> per line, the format Piper trains from.</summary>
    public static void WriteList(string path, IEnumerable<VoiceLabLine> lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines.Select(l => $"{l.Id}|{l.Text}"), new System.Text.UTF8Encoding(false));
    }

    /// <summary>A reading speed of 150 words a minute, for the "about N minutes" in the lab.</summary>
    public static double Minutes(IEnumerable<VoiceLabLine> lines) =>
        lines.Sum(l => l.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length) / 150.0;
}
