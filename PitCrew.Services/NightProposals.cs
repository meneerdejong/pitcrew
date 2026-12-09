using System.Globalization;
using System.Text.Json;

namespace PitCrewSharp.Services;

/// <summary>
/// What the night's agent proposed (Server/tools/archive/night.py step 6): a debrief, points for the next sessions and
/// changes to the coaches' lines, one file per night in <see cref="DefaultFolder"/>\proposals\yyyy-MM-dd.json. The app
/// shows them in Coach settings > Proposals; a change the user takes goes into his own lines (the user layer of
/// <see cref="ResponseManager"/>), nothing changes by itself. On the owner's game PC the folder is a junction to the
/// archive; a player in the Lokaal mode gets it from his own PitCrew.Night. Without the folder there is nothing to show.
/// </summary>
public sealed class NightProposalStore
{
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Night");

    /// <summary>How many nights back the list goes: older proposals are about lines the player has long heard since.</summary>
    public const int Nights = 14;

    private readonly string _folder;

    public NightProposalStore(string? folder = null)
    {
        _folder = string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder;
    }

    public string Folder => _folder;
    public string ProposalsFolder => Path.Combine(_folder, "proposals");
    public bool Available => Directory.Exists(ProposalsFolder);

    /// <summary>The nights with proposals, newest first, at most <see cref="Nights"/>. An unreadable file is left out.</summary>
    public IReadOnlyList<NightProposalSet> All()
    {
        var list = new List<NightProposalSet>();
        if (!Available) return list;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(ProposalsFolder, "????-??-??.json").OrderByDescending(Path.GetFileName).Take(Nights).ToList();
        }
        catch (IOException) { return list; }
        catch (UnauthorizedAccessException) { return list; }
        foreach (var file in files)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (Parse(Path.GetFileNameWithoutExtension(file), doc.RootElement) is { } set) list.Add(set);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"[NightProposals] {file}: {ex.Message}");
            }
        }
        return list;
    }

    /// <summary>One night's file as the app sees it; null when it holds nothing to show.</summary>
    public static NightProposalSet? Parse(string date, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        static string S(JsonElement e, string key) =>
            e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        static IEnumerable<JsonElement> Items(JsonElement e, string key) =>
            e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

        var points = Items(root, "aandachtspunten").Where(p => p.ValueKind == JsonValueKind.Object)
            .Select(p => new NightPoint(S(p, "game"), S(p, "baan"), S(p, "auto"), S(p, "punt"), S(p, "waarom")))
            .Where(p => p.Point.Length > 0).ToList();
        var texts = new List<NightProposal>();
        int i = 0;
        foreach (var p in Items(root, "tekstvoorstellen").Where(p => p.ValueKind == JsonValueKind.Object))
        {
            var proposal = new NightProposal($"{date}|{S(p, "coach")}|{S(p, "trigger")}|{S(p, "taal")}|{i++}", date,
                ResponseManager.CurrentCoach(S(p, "coach")), S(p, "trigger"), S(p, "taal").ToLowerInvariant(),
                S(p, "huidige_tekst"), S(p, "voorstel"), S(p, "waarom"));
            if (proposal.Coach.Length == 0 || proposal.Trigger.Length == 0 || proposal.Lang.Length == 0
                || proposal.Current.Length == 0 || proposal.Proposed.Length == 0 || proposal.Proposed == proposal.Current) continue;
            texts.Add(proposal);
        }
        var observations = Items(root, "observaties").Where(o => o.ValueKind == JsonValueKind.String)
            .Select(o => (o.GetString() ?? "").Trim()).Where(o => o.Length > 0).ToList();
        var debrief = S(root, "debrief");
        if (points.Count == 0 && texts.Count == 0 && debrief.Length == 0) return null;
        return new NightProposalSet(date, debrief, points, texts, observations);
    }

    /// <summary>
    /// The lines of a trigger after taking a proposal: the one line the night quoted is replaced, the others stay. Null
    /// when that line is not there any more (the user or a server update changed it since): then the proposal is stale.
    /// </summary>
    public static List<string>? Apply(IReadOnlyList<string> lines, string current, string proposed)
    {
        int at = -1;
        for (int i = 0; i < lines.Count; i++)
            if (string.Equals(lines[i].Trim(), current.Trim(), StringComparison.Ordinal)) { at = i; break; }
        if (at < 0) return null;
        var result = lines.ToList();
        result[at] = proposed.Trim();
        return result;
    }
}

/// <summary>A point the agent raised for the next sessions, as the night wrote it (the agent writes in the owner's language).</summary>
public sealed record NightPoint(string Game, string Track, string Car, string Point, string Why);

/// <summary>One proposed change to a coach's line: the line as the night saw it and the wording it proposes.</summary>
public sealed record NightProposal(string Id, string Date, string Coach, string Trigger, string Lang, string Current, string Proposed, string Why);

public sealed record NightProposalSet(string Date, string Debrief, IReadOnlyList<NightPoint> Points, IReadOnlyList<NightProposal> Texts,
                                      IReadOnlyList<string> Observations)
{
    /// <summary>The night's date for a label, in the app's culture ("1 november 2026"); the file name when it is not a date.</summary>
    public string DateLabel(CultureInfo culture) =>
        DateTime.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("D", culture) : Date;
}

/// <summary>
/// What the user did with a proposal, kept per profile (the user's lines are per profile too). Taken: the lines before
/// the change are kept, so Undo puts them back (null: the trigger had no own lines, Undo removes it from the user layer).
/// </summary>
public sealed class NightDecision
{
    /// <summary>"taken", "left", "gone" (the quoted line was not there any more) or "refused" (the coach cannot say the new line).</summary>
    public string Status { get; set; } = "";
    public DateTime When { get; set; }
    public List<string>? PreviousOwn { get; set; }
}
