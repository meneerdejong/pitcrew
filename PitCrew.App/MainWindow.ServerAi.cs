using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;
using PitCrewSharp.Core.Championship;

namespace PitCrewSharp.App;

/// <summary>
/// The AI drivers of the PitCrew AMS2 server into the game's custom AI files (Core/Championship/ServerAiFiles.cs): at the
/// start, once logged in, and every 30 minutes. AMS2 reads those files when it starts, so a change on the admin page counts
/// from the next start of the game. Files of a championship or the player's own are left alone.
/// </summary>
public partial class MainWindow
{
    private DispatcherTimer? _serverAiTimer;
    private string _serverAiStamp = "";

    private void StartServerAiSync()
    {
        _ = SyncServerAiAsync();
        _serverAiTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        _serverAiTimer.Tick += (_, _) => _ = SyncServerAiAsync();
        _serverAiTimer.Start();
    }

    private async Task SyncServerAiAsync()
    {
        try
        {
            if (!_apiClient.IsLoggedIn) return;
            string? dir = Ams2Install.CustomAiDriversDir();
            if (dir == null) return;   // no AMS2 on this PC
            var data = await _apiClient.GetJsonAsync("/api/ams2/ai-roster");
            if (data is not { } d || !d.TryGetProperty("classes", out var classesJson) || classesJson.ValueKind != JsonValueKind.Object)
                return;
            string stamp = d.TryGetProperty("updated_at", out var u) ? u.ToString() : "";
            var classes = new Dictionary<string, List<ServerAiFiles.Entry>>();
            foreach (var cls in classesJson.EnumerateObject())
            {
                var entries = new List<ServerAiFiles.Entry>();
                foreach (var e in cls.Value.EnumerateArray())
                {
                    var skills = new Dictionary<string, double>();
                    if (e.TryGetProperty("skills", out var sk) && sk.ValueKind == JsonValueKind.Object)
                        foreach (var s in sk.EnumerateObject())
                            if (s.Value.TryGetDouble(out var v)) skills[s.Name] = v;
                    string livery = Str(e, "livery_name");
                    if (livery.Length > 0) entries.Add(new ServerAiFiles.Entry(Str(e, "name"), Str(e, "country"), livery, skills));
                }
                classes[cls.Name] = entries;
            }
            var result = await Task.Run(() => ServerAiFiles.Write(dir, classes));
            string summary = $"{classes.Count} classes, written [{string.Join(", ", result.Written)}], unchanged {result.Unchanged.Count}"
                + (result.KeptOwn.Count > 0 ? $", own file kept [{string.Join(", ", result.KeptOwn)}]" : "")
                + (result.Removed.Count > 0 ? $", removed [{string.Join(", ", result.Removed)}]" : "");
            if (result.Written.Count > 0 || result.Removed.Count > 0 || stamp != _serverAiStamp) LogAction("ServerAi", summary);
            _serverAiStamp = stamp;
        }
        catch (Exception ex)
        {
            LogAction("ServerAiError", ex.Message);
        }
    }
}
