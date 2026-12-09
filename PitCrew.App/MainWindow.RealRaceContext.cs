using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Real racing for the coaches answering with the AI on the talk-back button. The owner asked Fred about the last real F1 race
/// and Max Verstappen (24 October 2026) and Codex answered from its own memory, while PitCrew has its own report of every race:
/// the results and Fred &amp; Ed's commentary (the Real races tab, from the PitCrew server). Those go with the question as
/// context: the last F1 race and the next one. Fred always gets them; Jack and Carlo when the question is about real racing.
/// Fetched with the login (the coach tools run without it under Codex), kept half an hour per language.
/// </summary>
public partial class MainWindow
{
    private (DateTime At, string Lang, string Text)? _realRaceContext;

    private static readonly Regex RealRacingWords = new(
        @"\b(f1|formula ?(1|one)|formule ?(1|een)|formel ?(1|eins)|grand prix|gp|verstappen|hamilton|leclerc|norris|piastri|russell|"
        + @"alonso|antonelli|sainz|real race|echte race|wereldkampioen\w*|world champion\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The real-race reports as context for a talk-back question, or null (not asked about, no login, nothing on the server).</summary>
    private async Task<string?> RealRaceContextAsync(string coach, string question)
    {
        if (coach != "Fred" && !RealRacingWords.IsMatch(question)) return null;
        if (!_apiClient.IsLoggedIn) return null;
        string lang = L.Lang;
        if (_realRaceContext is { } cached && cached.Lang == lang && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(30))
            return cached.Text;
        try
        {
            var text = await BuildRealRaceContextAsync(lang);
            if (text != null) _realRaceContext = (DateTime.UtcNow, lang, text);
            return text;
        }
        catch (Exception ex)
        {
            LogAction("TalkBack", $"real races not read: {ex.Message}");
            return null;
        }
    }

    private async Task<string?> BuildRealRaceContextAsync(string lang)
    {
        int season = DateTime.UtcNow.Year;
        var races = Races(await _apiClient.GetRealRacesAsync("f1", season));
        var finished = races.Where(r => r.Status == "completed" && r.Winner.Length > 0).ToList();
        if (finished.Count == 0)   // early in the year: the last race of last season
            finished = Races(await _apiClient.GetRealRacesAsync("f1", season - 1)).Where(r => r.Status == "completed" && r.Winner.Length > 0).ToList();
        var last = finished.LastOrDefault();
        var next = races.FirstOrDefault(r => r.Status == "upcoming");
        if (last == null && next == null) return null;

        var sb = new StringBuilder();
        sb.AppendLine("REAL RACING: PitCrew's own reports of real races from its server (the same as the app's Real races tab): the results "
                      + "and Fred & Ed's commentary. Use them for questions about real racing and real drivers; beyond them you do not "
                      + "know, so say so rather than guess.");
        if (last != null && await _apiClient.GetRealRaceReportAsync(last.Id, lang) is { } lastReport
            && lastReport.TryGetProperty("report", out var report))
        {
            sb.AppendLine($"Last F1 race: {JsonText(report, "race_name")} at {JsonText(report, "circuit_name")}, {JsonText(report, "date")}.");
            if (report.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                var top = results.EnumerateArray().Take(10).Select(r =>
                    $"{JsonText(r, "position")}. {JsonText(r, "driver")} ({JsonText(r, "constructor")}){(JsonText(r, "time") is { Length: > 0 } t ? ", " + t : "")}");
                sb.AppendLine("Result: " + string.Join("; ", top) + ".");
            }
            if (JsonText(report, "fred_commentary") is { Length: > 0 } commentary)
                sb.AppendLine("Fred & Ed's commentary on it: " + ClipText(commentary, 1500));
        }
        if (next != null)
        {
            sb.AppendLine($"Next F1 race: {next.Name} at {next.Circuit}, {next.Date}.");
            if (await _apiClient.GetRealRaceReportAsync(next.Id, lang) is { } nextReport && nextReport.TryGetProperty("report", out var preview)
                && JsonText(preview, "fred_commentary") is { Length: > 0 } previewText)
                sb.AppendLine("Fred & Ed's preview: " + ClipText(previewText, 800));
        }
        return sb.ToString();
    }

    private sealed record RealRace(string Id, string Name, string Circuit, string Date, string Winner, string Status);

    private static List<RealRace> Races(JsonElement? list)
    {
        var races = new List<RealRace>();
        if (list is not { } l || !l.TryGetProperty("races", out var array) || array.ValueKind != JsonValueKind.Array) return races;
        foreach (var r in array.EnumerateArray())
            races.Add(new RealRace(JsonText(r, "race_id"), JsonText(r, "race_name"), JsonText(r, "circuit_name"), JsonText(r, "date"), JsonText(r, "winner"),
                JsonText(r, "status") is { Length: > 0 } s ? s : "completed"));
        return races;
    }

    private static string JsonText(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        } : "";

    private static string ClipText(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + "…";
}
