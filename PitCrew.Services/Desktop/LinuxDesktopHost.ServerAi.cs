using System.Text.Json;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private string _serverAiStamp = "";

    /// <summary>
    /// The AI drivers of the PitCrew AMS2 server into the game's custom AI files, as Windows' MainWindow.ServerAi does. AMS2 reads those
    /// when it starts, so a change counts from the next start of the game. ServerAiFiles leaves a championship's or the player's own file alone.
    /// </summary>
    public async Task<ServerAiFiles.Result?> SyncServerAiAsync(CancellationToken expectedProfile, string? folder = null)
    {
        PitCrewApiClient api;
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken || OfflineMode || !_api.IsLoggedIn) return null;
            api = _api;
        }
        try
        {
            var directory = folder ?? Ams2Install.CustomAiDriversDir();
            if (directory == null) return null;
            if (ParseServerAi(await api.GetJsonAsync("/api/ams2/ai-roster")) is not { } roster) return null;
            var result = await Task.Run(() => ServerAiFiles.Write(directory, roster.Classes), expectedProfile);
            if (result.Written.Count > 0 || result.Removed.Count > 0 || roster.Stamp != _serverAiStamp)
                Log($"{roster.Classes.Count} classes, written [{string.Join(", ", result.Written)}], unchanged {result.Unchanged.Count}, own file kept [{string.Join(", ", result.KeptOwn)}], removed [{string.Join(", ", result.Removed)}]", "server-ai");
            _serverAiStamp = roster.Stamp;
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(ex.Message, "server-ai");
            return null;
        }
    }

    public static (Dictionary<string, List<ServerAiFiles.Entry>> Classes, string Stamp)? ParseServerAi(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("classes", out var classes) || classes.ValueKind != JsonValueKind.Object) return null;
        static string Text(JsonElement item, string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        var parsed = new Dictionary<string, List<ServerAiFiles.Entry>>();
        foreach (var vehicleClass in classes.EnumerateObject())
        {
            var entries = new List<ServerAiFiles.Entry>();
            if (vehicleClass.Value.ValueKind == JsonValueKind.Array)
                foreach (var item in vehicleClass.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var skills = new Dictionary<string, double>();
                    if (item.TryGetProperty("skills", out var values) && values.ValueKind == JsonValueKind.Object)
                        foreach (var skill in values.EnumerateObject())
                            if (skill.Value.ValueKind == JsonValueKind.Number) skills[skill.Name] = skill.Value.GetDouble();
                    if (Text(item, "livery_name") is { Length: > 0 } livery) entries.Add(new ServerAiFiles.Entry(Text(item, "name"), Text(item, "country"), livery, skills));
                }
            parsed[vehicleClass.Name] = entries;
        }
        return (parsed, root.TryGetProperty("updated_at", out var stamp) ? stamp.ToString() : "");
    }

    /// <summary>Everyone on the roster in the season's language, so the drivers without a seat also exist on the server. Their role and background go along: the Paddock uses them.</summary>
    public async Task<bool> PushRosterAsync(string language)
    {
        var everyone = SeedData.GetInitialDrivers(language);
        PitCrewApiClient api;
        lock (_state)
        {
            if (_disposed || OfflineMode || !_api.IsLoggedIn || everyone.Count == 0) return false;
            api = _api;
        }
        var (ok, _) = await api.PostJsonAsync("/api/championship/roster", new
        {
            drivers = everyone.Select(d => new { name = d.Name, country = d.Country, language = SeedData.LanguageOfCountry(d.Country) ?? language, title_role = d.TitleRole, backstory = d.Backstory }).ToList(),
        });
        Log(ok ? $"{everyone.Count} drivers" : "not accepted", "roster");
        return ok;
    }
}
