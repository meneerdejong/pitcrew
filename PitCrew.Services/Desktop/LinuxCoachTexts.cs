using System.Text.Json;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Windows-compatible per-profile user overrides for coach response lines.</summary>
public static class LinuxCoachTexts
{
    private static readonly string[] Coaches = ["Jack", "Carlo", "Fred"];
    public static Dictionary<string, Dictionary<string, List<string>>> Read(LocalTelemetryStore store, string coach)
    {
        var json = store.GetCoachSetting(coach.ToLowerInvariant() + "_coach_texts");
        var result = string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, List<string>>>>(json) ?? new();
        if (result.Any(language => language.Value == null || language.Value.Any(item => item.Value == null || item.Value.Any(line => line == null))))
            throw new JsonException("Invalid coach text data");
        return result;
    }
    public static void Load(LocalTelemetryStore store, ResponseManager responses)
    {
        responses.ClearUserTexts();
        foreach (var coach in Coaches)
        {
            try { foreach (var (lang, texts) in Read(store, coach)) responses.SetUserTexts(coach, lang, texts); }
            catch (JsonException) { /* Leave malformed data untouched for recovery. */ }
        }
    }
    /// <summary>Preserve other triggers and languages; reject unsupported placeholders without changing stored or active lines.</summary>
    public static bool Set(LocalTelemetryStore store, ResponseManager responses, string coach, string lang, string trigger, List<string> lines)
    {
        return LinuxNightProposalExport.WithProfileLock(store, () => SetLocked(store, responses, coach, lang, trigger, lines));
    }
    private static bool SetLocked(LocalTelemetryStore store, ResponseManager responses, string coach, string lang, string trigger, List<string> lines)
    {
        if (!Coaches.Contains(coach) || !responses.GetTriggerTypes(coach).Contains(trigger)) return false;
        var all = Read(store, coach);
        var before = all.GetValueOrDefault(lang) ?? new();
        var after = before.ToDictionary(x => x.Key, x => x.Value.ToList());
        var clean = lines.Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        var defaults = responses.DefaultTexts(lang, coach, trigger) ?? responses.DefaultTexts("en", coach, trigger) ?? [];
        if (clean.SequenceEqual(defaults)) after.Remove(trigger); else after[trigger] = clean;
        var refused = responses.SetUserTexts(coach, lang, after);
        if (refused.Count > 0) { responses.SetUserTexts(coach, lang, before); return false; }
        try
        {
            if (after.Count == 0) all.Remove(lang); else all[lang] = after;
            store.SaveCoachSetting(coach.ToLowerInvariant() + "_coach_texts", all.Count == 0 ? "" : JsonSerializer.Serialize(all));
            return true;
        }
        catch { responses.SetUserTexts(coach, lang, before); throw; }
    }
}
