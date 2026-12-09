using System.Text.Json;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private readonly SemaphoreSlim _coachTextDownloads = new(1, 1);
    private string CoachTextCachePath => Path.Combine(DataRoot, "coach_texts_server.json");
    public event Action? ServerCoachTextsChanged;

    private void LoadServerCoachTextCache()
    {
        try
        {
            if (!File.Exists(CoachTextCachePath)) return;
            var cache = JsonSerializer.Deserialize<Dictionary<string, List<CoachTextRow>>>(File.ReadAllText(CoachTextCachePath));
            if (cache == null) return;
            foreach (var (language, rows) in cache)
                if (rows != null && rows.All(row => row != null && row.Coach != null && row.Trigger != null && row.Text != null)) Responses.ApplyServerUpdates(language, rows);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { Log("Coach text cache: " + error.Message); }
    }

    /// <summary>Fetch only PitCrew's published lines. Personal edits retain precedence and are never submitted here.</summary>
    public async Task<int?> RefreshServerCoachTextsAsync(CancellationToken profile, string language)
    {
        if (!new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" }.Contains(language)) return null;
        PitCrewApiClient api;
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || OfflineMode || !_api.IsLoggedIn) return null;
            api = _api;
        }
        await _coachTextDownloads.WaitAsync(profile);
        try
        {
            var builtIn = Responses.BuiltInGenerated;
            long since = builtIn == DateTime.MinValue ? 0 : new DateTimeOffset(builtIn, TimeSpan.Zero).ToUnixTimeSeconds();
            var response = await api.SyncResponsesAsync(language, since);
            if (response is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("responses", out var array) || array.ValueKind != JsonValueKind.Array) return null;
            var rows = new List<CoachTextRow>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("updated_unix", out var updated) || updated.ValueKind != JsonValueKind.Number || !updated.TryGetInt64(out var timestamp)) return null;
                if (!item.TryGetProperty("coach", out var coach) || coach.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("trigger_type", out var trigger) || trigger.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("variant_index", out var index) || index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var variant) ||
                    !item.TryGetProperty("response_text", out var text) || text.ValueKind != JsonValueKind.String) return null;
                rows.Add(new(coach.GetString()!, trigger.GetString()!, variant, text.GetString()!, timestamp));
            }
            int taken;
            lock (_state)
            {
                if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || !ReferenceEquals(api, _api)) return null;
                Dictionary<string, List<CoachTextRow>> cache;
                try
                {
                    cache = File.Exists(CoachTextCachePath)
                        ? JsonSerializer.Deserialize<Dictionary<string, List<CoachTextRow>>>(File.ReadAllText(CoachTextCachePath)) ?? new()
                        : new();
                    cache[language] = rows;
                    WriteJson(CoachTextCachePath, cache);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                { Log("Coach text cache: " + error.Message); }
                taken = Responses.ApplyServerUpdates(language, rows);
            }
            ServerCoachTextsChanged?.Invoke();
            return taken;
        }
        finally { _coachTextDownloads.Release(); }
    }

    private void QueueServerCoachTexts()
    {
        if (!_started || OfflineMode || !_api.IsLoggedIn) return;
        var profile = ProfileToken; var language = Settings.Language;
        QueueWork(async () => await RefreshServerCoachTextsAsync(profile, language));
    }
}
