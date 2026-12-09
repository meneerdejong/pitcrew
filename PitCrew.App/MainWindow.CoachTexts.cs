using System.IO;
using System.Text.Json;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;
using IOPath = System.IO.Path;

namespace PitCrewSharp.App;

/// <summary>
/// What the coaches say, beyond the lines built into the app: the user's own edits (Coach settings > Response
/// templates, kept per profile) and PitCrew's updates from the server (kept for all profiles on this PC, so they also
/// work offline). <see cref="ResponseManager"/> lays them over the built-in lines.
/// </summary>
public partial class MainWindow
{
    private static readonly string[] CoachPersonas = { "jack", "carlo", "fred" };

    /// <summary>Per profile: persona -> language -> trigger -> lines. Only triggers the user changed.</summary>
    private static string UserCoachTextsKey(string persona) => $"{persona}_coach_texts";

    private string ServerCoachTextsCachePath => IOPath.Combine(_pitcrewFolder, "coach_texts_server.json");

    private readonly HashSet<string> _coachTextsRefreshed = new();

    /// <summary>The user's edits and the cached server updates, into the coaches. At start-up and after a login.</summary>
    private void LoadCoachTexts()
    {
        LoadServerCoachTextsCache();
        LoadUserCoachTexts();
    }

    private void LoadUserCoachTexts()
    {
        _responseManager.ClearUserTexts();
        int triggers = 0;
        var refused = new List<string>();
        foreach (var persona in CoachPersonas)
        {
            var coach = PersonaToCoachName(persona);
            foreach (var (lang, texts) in ReadUserCoachTexts(persona))
            {
                refused.AddRange(_responseManager.SetUserTexts(coach, lang, texts).Select(t => $"{coach}/{lang}/{t}"));
                triggers += texts.Count;
            }
        }
        if (triggers > 0) LogAction("CoachTexts", $"own lines for {triggers} triggers" + (refused.Count > 0 ? $", refused: {string.Join(", ", refused)}" : ""));
    }

    private Dictionary<string, Dictionary<string, List<string>>> ReadUserCoachTexts(string persona)
    {
        var json = _localStore.GetCoachSetting(UserCoachTextsKey(persona));
        if (string.IsNullOrEmpty(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, List<string>>>>(json) ?? new();
        }
        catch (JsonException ex)
        {
            LogAction("CoachTextsError", $"{persona}: {ex.Message}");
            return new();
        }
    }

    /// <summary>
    /// Keep the user's lines of one coach in one language (only the triggers that differ from the default) and give
    /// them to the coach. Returns the triggers that were refused (a {n} the code never fills in).
    /// </summary>
    private List<string> SaveUserCoachTexts(string persona, string lang, Dictionary<string, List<string>> edits)
    {
        var all = ReadUserCoachTexts(persona);
        if (edits.Count == 0) all.Remove(lang);
        else all[lang] = edits;

        var refused = _responseManager.SetUserTexts(PersonaToCoachName(persona), lang, edits);
        foreach (var trigger in refused)
            all[lang].Remove(trigger);
        if (all.TryGetValue(lang, out var left) && left.Count == 0) all.Remove(lang);

        _localStore.SaveCoachSetting(UserCoachTextsKey(persona), all.Count == 0 ? "" : JsonSerializer.Serialize(all));
        return refused;
    }

    private void LoadServerCoachTextsCache()
    {
        try
        {
            if (!File.Exists(ServerCoachTextsCachePath)) return;
            var cache = JsonSerializer.Deserialize<Dictionary<string, List<CoachTextRow>>>(File.ReadAllText(ServerCoachTextsCachePath)) ?? new();
            foreach (var (lang, rows) in cache)
                _responseManager.ApplyServerUpdates(lang, rows);
        }
        catch (Exception ex)
        {
            LogAction("CoachTextsError", $"server cache: {ex.Message}");
        }
    }

    /// <summary>
    /// Ask the server which lines of a language PitCrew changed after this app was built, and use them. Without a login
    /// or a connection the cached ones stay. Once per language per run, unless <paramref name="force"/>.
    /// </summary>
    private async Task<int?> RefreshCoachTextsFromServerAsync(string lang, bool force = false)
    {
        if (!_apiClient.IsLoggedIn || string.IsNullOrEmpty(lang)) return null;
        if (!force && !_coachTextsRefreshed.Add(lang)) return null;

        long since = new DateTimeOffset(_responseManager.BuiltInGenerated, TimeSpan.Zero).ToUnixTimeSeconds();
        var result = await _apiClient.SyncResponsesAsync(lang, since);
        if (result is not { } root || !root.TryGetProperty("responses", out var array)) return null;

        var rows = new List<CoachTextRow>();
        foreach (var r in array.EnumerateArray())
        {
            // A server without updated_unix does not know which lines are newer than ours: nothing from it is used
            if (!r.TryGetProperty("updated_unix", out var updated) || updated.ValueKind != JsonValueKind.Number) continue;
            rows.Add(new CoachTextRow(
                r.GetProperty("coach").GetString() ?? "",
                r.GetProperty("trigger_type").GetString() ?? "",
                r.GetProperty("variant_index").GetInt32(),
                r.GetProperty("response_text").GetString() ?? "",
                updated.GetInt64()));
        }

        int taken = _responseManager.ApplyServerUpdates(lang, rows);
        try
        {
            var cache = File.Exists(ServerCoachTextsCachePath)
                ? JsonSerializer.Deserialize<Dictionary<string, List<CoachTextRow>>>(File.ReadAllText(ServerCoachTextsCachePath)) ?? new()
                : new();
            cache[lang] = rows;
            File.WriteAllText(ServerCoachTextsCachePath, JsonSerializer.Serialize(cache));
        }
        catch (Exception ex)
        {
            LogAction("CoachTextsError", $"server cache: {ex.Message}");
        }
        LogAction("CoachTexts", $"server {lang}: {taken} updated triggers");
        if (_currentCoachSubTab == 1 && _currentResponseLang == lang) Dispatcher.Invoke(RenderResponses);
        return taken;
    }
}
