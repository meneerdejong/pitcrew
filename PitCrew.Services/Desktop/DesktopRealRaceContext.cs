using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Published real-race reports for a coach's spoken AI answer, scoped to one signed-in profile.</summary>
public sealed class DesktopRealRaceContext
{
    private static readonly Regex RacingWords = new(
        @"\b(f1|formula ?(1|one)|formule ?(1|een)|formel ?(1|eins)|grand prix|gp|verstappen|hamilton|leclerc|norris|piastri|russell|" +
        @"alonso|antonelli|sainz|real race|echte race|wereldkampioen\w*|world champion\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly SemaphoreSlim _fetch = new(1, 1);
    private (PitCrewApiClient Api, CancellationToken Profile, string Language, DateTime At, string Text)? _cache;

    public async Task<string?> GetAsync(PitCrewApiClient api, CancellationToken profile, string coach, string question,
        string language, CancellationToken cancellationToken = default)
    {
        if (coach != "Fred" && !RacingWords.IsMatch(question)) return null;
        if (!api.IsLoggedIn || profile.IsCancellationRequested || cancellationToken.IsCancellationRequested) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(profile, cancellationToken);
        var token = linked.Token;
        await _fetch.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!api.IsLoggedIn) return null;
            if (_cache is { } cached && ReferenceEquals(cached.Api, api) && cached.Profile == profile && cached.Language == language
                && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(30)) return cached.Text;
            var text = await BuildAsync(api, language, DateTime.UtcNow.Year, token);
            token.ThrowIfCancellationRequested();
            if (!api.IsLoggedIn) return null;
            if (text != null) _cache = (api, profile, language, DateTime.UtcNow, text);
            return text;
        }
        finally { _fetch.Release(); }
    }

    private sealed record Race(string Id, string Name, string Circuit, string Date, string Winner, string Status);

    private static async Task<string?> BuildAsync(PitCrewApiClient api, string language, int season, CancellationToken token)
    {
        var races = ReadRaces(await api.GetRealRacesAsync("f1", season, token));
        token.ThrowIfCancellationRequested();
        var finished = races.Where(r => r.Status == "completed" && r.Winner.Length > 0).ToList();
        if (finished.Count == 0)
            finished = ReadRaces(await api.GetRealRacesAsync("f1", season - 1, token))
                .Where(r => r.Status == "completed" && r.Winner.Length > 0).ToList();
        token.ThrowIfCancellationRequested();
        var last = finished.LastOrDefault();
        var next = races.FirstOrDefault(r => r.Status == "upcoming");
        if (last == null && next == null) return null;

        var result = new StringBuilder();
        result.AppendLine("REAL RACING: Use these race results and commentary for questions about real racing and real drivers. " +
            "Beyond these facts you do not know, so say so rather than guess. Speak in PitCrew's own voice and do not name or cite sources.");
        if (last != null && await api.GetRealRaceReportAsync(last.Id, language, token) is { ValueKind: JsonValueKind.Object } lastReport
            && lastReport.TryGetProperty("report", out var report) && report.ValueKind == JsonValueKind.Object)
        {
            result.AppendLine($"Last F1 race: {Text(report, "race_name")} at {Text(report, "circuit_name")}, {Text(report, "date")}.");
            if (report.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                var top = results.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object).Take(10).Select(r =>
                    $"{Text(r, "position")}. {Text(r, "driver")} ({Text(r, "constructor")}){(Text(r, "time") is { Length: > 0 } t ? ", " + t : "")}");
                result.AppendLine("Result: " + string.Join("; ", top) + ".");
            }
            if (Text(report, "fred_commentary") is { Length: > 0 } commentary)
                result.AppendLine("Fred & Ed's commentary on it: " + Clip(commentary, 1500));
        }
        token.ThrowIfCancellationRequested();
        if (next != null)
        {
            result.AppendLine($"Next F1 race: {next.Name} at {next.Circuit}, {next.Date}.");
            if (await api.GetRealRaceReportAsync(next.Id, language, token) is { ValueKind: JsonValueKind.Object } nextReport
                && nextReport.TryGetProperty("report", out var preview) && preview.ValueKind == JsonValueKind.Object
                && Text(preview, "fred_commentary") is { Length: > 0 } previewText)
                result.AppendLine("Fred & Ed's preview: " + Clip(previewText, 800));
        }
        token.ThrowIfCancellationRequested();
        return result.ToString();
    }

    private static List<Race> ReadRaces(JsonElement? root)
    {
        var races = new List<Race>();
        if (root is not { ValueKind: JsonValueKind.Object } list || !list.TryGetProperty("races", out var array) || array.ValueKind != JsonValueKind.Array) return races;
        foreach (var row in array.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var id = Text(row, "race_id");
            if (id.Length == 0) continue;
            races.Add(new Race(id, Text(row, "race_name"), Text(row, "circuit_name"), Text(row, "date"), Text(row, "winner"),
                Text(row, "status") is { Length: > 0 } status ? status : "completed"));
        }
        return races;
    }

    private static string Text(JsonElement item, string key) => item.TryGetProperty(key, out var value) ? value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        _ => ""
    } : "";
    private static string Clip(string text, int limit) => text.Length <= limit ? text : text[..limit].TrimEnd() + "…";
}
