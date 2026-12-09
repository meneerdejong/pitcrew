using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PitCrewSharp.Services;

/// <summary>
/// Fred en Ed op een PitCrew-server: leest de gebeurtenissenlog van de AMS2
/// Dedicated Server op deze pc en geeft wat de telemetrie niet (zeker) weet
/// door aan <see cref="RaceCommentary"/>: wie wie raakte (beide namen, de
/// kracht), afsnijden boven de straf-drempel, wie de race director eruit zette
/// (uit state.json van de pitcrew-addon) en wie de verbinding verbrak.
///
/// Alleen als de speler zelf in die sessie zit: de server kan ook een race van
/// anderen draaien terwijl je ergens anders rijdt. Is er geen dedicated server
/// op deze pc, dan kijkt hij eens per minuut en doet verder niets.
///
/// Inloggen: de gebruiker "pitcrew" uit server.cfg (die zette PitCrew er zelf
/// in), zoals het kampioenschap.
/// </summary>
public sealed class Ams2ServerFeed : IDisposable
{
    /// <summary>Vanaf deze kracht (CollisionMagnitude) is het contact; vanaf de tweede een crash. Alleen als
    /// er geen instellingen van de addon zijn: dan gelden de drempels van de race director (adminpagina,
    /// director.impact_min en impact_heavy), zodat die één keer op de echte waarden af te stellen zijn.</summary>
    public const int ContactMagnitude = 3000;
    public const int CrashMagnitude = 10000;
    private static readonly TimeSpan ThresholdsEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PairQuiet = TimeSpan.FromSeconds(8);

    private readonly RaceCommentary _commentary;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly CancellationTokenSource _stop = new();

    private string? _install;
    private string _baseUrl = "http://127.0.0.1:9000";
    private string? _auth;

    // Wat we van de lopende sessie weten.
    private long _nextIndex = -1;
    private readonly Dictionary<long, string> _participants = new();
    private readonly Dictionary<long, string> _members = new();
    private readonly Dictionary<string, DateTime> _recentPairs = new();
    private readonly HashSet<string> _kicked = new(StringComparer.OrdinalIgnoreCase);
    private int _contactMagnitude = ContactMagnitude;
    private int _crashMagnitude = CrashMagnitude;
    private DateTime _thresholdsReadAt = DateTime.MinValue;

    public Ams2ServerFeed(RaceCommentary commentary)
    {
        _commentary = commentary;
    }

    public void Start() => Task.Run(() => LoopAsync(_stop.Token));

    public void Dispose()
    {
        _stop.Cancel();
        _http.Dispose();
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(60);
            try
            {
                if (Connect())
                    wait = await PollAsync(token) ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(5);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                AppLog.Coaching.Append($"{DateTime.Now:HH:mm:ss} ams2-feed: {ex.Message}{Environment.NewLine}");
                wait = TimeSpan.FromSeconds(15);
            }
            try { await Task.Delay(wait, token); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Server gevonden en de login uit server.cfg gelezen?</summary>
    private bool Connect()
    {
        _install ??= Ams2DedicatedServer.FindInstallPath();
        if (_install == null) return false;
        if (_auth != null) return true;
        var cfg = System.IO.Path.Combine(_install, "server.cfg");
        if (!System.IO.File.Exists(cfg)) return false;
        var text = System.IO.File.ReadAllText(cfg);
        var user = Regex.Match(text, "\"pitcrew\"\\s*:\\s*\"([^\"]+)\"");
        if (!user.Success) return false;
        _auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("pitcrew:" + user.Groups[1].Value));
        var port = Regex.Match(text, @"(?m)^\s*httpApiPort\s*:\s*(\d+)");
        if (port.Success) _baseUrl = "http://127.0.0.1:" + port.Groups[1].Value;
        return true;
    }

    private async Task<JsonElement?> GetAsync(string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", _auth);
        using var response = await _http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return doc.RootElement.TryGetProperty("response", out var r) ? r.Clone() : null;
    }

    /// <summary>Eén ronde. True als de speler in een lopende sessie op de server zit.</summary>
    private async Task<bool> PollAsync(CancellationToken token)
    {
        JsonElement? status;
        try { status = await GetAsync("/api/session/status?members=true&participants=true&attributes=true", token); }
        catch (HttpRequestException) { return Reset(); }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { return Reset(); }
        if (status is not { } s || s.GetProperty("state").GetString() != "Running") return Reset();

        _members.Clear();
        bool playerHere = false;
        string player = _commentary.PlayerName;
        foreach (var m in s.GetProperty("members").EnumerateArray())
        {
            var name = m.GetProperty("name").GetString() ?? "";
            _members[m.GetProperty("refid").GetInt64()] = name;
            if (player.Length > 0 && string.Equals(name, player, StringComparison.OrdinalIgnoreCase)) playerHere = true;
        }
        if (!playerHere) return Reset();
        foreach (var p in s.GetProperty("participants").EnumerateArray())
        {
            if (p.TryGetProperty("attributes", out var a) && a.TryGetProperty("Name", out var n))
                _participants[p.GetProperty("id").GetInt64()] = n.GetString() ?? "";
        }

        ReadThresholds();
        await ReadLogAsync(token);
        ReadKicks();
        _commentary.ServerFeedAlive(TimeSpan.FromSeconds(10));
        return true;
    }

    private bool Reset()
    {
        _nextIndex = -1;
        _participants.Clear();
        _recentPairs.Clear();
        _kicked.Clear();
        return false;
    }

    private async Task ReadLogAsync(CancellationToken token)
    {
        if (await GetAsync("/api/log/overview", token) is not { } overview) return;
        long first = overview.GetProperty("first").GetInt64();
        long end = first + overview.GetProperty("count").GetInt64();
        if (_nextIndex < 0 || _nextIndex > end)
        {
            // Net binnen (of de server is herstart): alleen wat er vanaf nu gebeurt.
            _nextIndex = end;
            return;
        }
        if (_nextIndex < first) _nextIndex = first;
        if (_nextIndex >= end) return;
        var count = Math.Min(end - _nextIndex, 200);
        if (await GetAsync($"/api/log/range?offset={_nextIndex}&count={count}", token) is not { } range) return;
        foreach (var ev in range.GetProperty("events").EnumerateArray())
        {
            _nextIndex = ev.GetProperty("index").GetInt64() + 1;
            Handle(ev);
        }
    }

    private string? ParticipantName(JsonElement ev)
    {
        if (!ev.TryGetProperty("participantid", out var pid) || pid.ValueKind != JsonValueKind.Number) return null;
        return _participants.TryGetValue(pid.GetInt64(), out var name) && name.Length > 0 ? name : null;
    }

    private void Handle(JsonElement ev)
    {
        var name = ev.GetProperty("name").GetString();
        var a = ev.TryGetProperty("attributes", out var attrs) ? attrs : default;
        int Int(string key) => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var v)
                               && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        switch (name)
        {
            case "ParticipantCreated":
                if (ev.TryGetProperty("participantid", out var pid) && pid.ValueKind == JsonValueKind.Number
                    && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("Name", out var n))
                    _participants[pid.GetInt64()] = n.GetString() ?? "";
                break;

            case "Impact":
            {
                int magnitude = Int("CollisionMagnitude");
                int otherId = Int("OtherParticipantId");
                var driver = ParticipantName(ev);
                if (magnitude < _contactMagnitude || driver == null || otherId < 0) break;
                if (!_participants.TryGetValue(otherId, out var other) || other.Length == 0) break;
                // Beide auto's melden dezelfde klap, en een duw duurt soms een paar meldingen: één keer per paar.
                var key = string.CompareOrdinal(driver, other) < 0 ? driver + "|" + other : other + "|" + driver;
                var now = DateTime.UtcNow;
                if (_recentPairs.TryGetValue(key, out var at) && now - at < PairQuiet) break;
                _recentPairs[key] = now;
                _commentary.PostServerEvent(new RaceCommentary.ServerEvent(
                    magnitude >= _crashMagnitude ? "crash" : "contact", driver, other));
                break;
            }

            case "CutTrackEnd":
            {
                int threshold = Int("PenaltyThreshold");
                var driver = ParticipantName(ev);
                if (driver != null && threshold > 0 && Int("PenaltyValue") >= threshold)
                    _commentary.PostServerEvent(new RaceCommentary.ServerEvent("track_limits", driver));
                break;
            }

            case "PlayerLeft":
            {
                if (ev.TryGetProperty("refid", out var refid) && refid.ValueKind == JsonValueKind.Number
                    && _members.TryGetValue(refid.GetInt64(), out var left) && !_kicked.Contains(left))
                    _commentary.PostServerEvent(new RaceCommentary.ServerEvent("left", left));
                break;
            }
        }
    }

    /// <summary>De drempels van de race director uit settings.json van de addon (de DS-agent schrijft die
    /// vanaf de adminpagina). Ontbreekt het bestand of een waarde, dan de standaard.</summary>
    private void ReadThresholds()
    {
        if (DateTime.UtcNow - _thresholdsReadAt < ThresholdsEvery) return;
        _thresholdsReadAt = DateTime.UtcNow;
        var path = System.IO.Path.Combine(_install!, "lua_output", "pitcrew", "settings.json");
        string? json = null;
        try { if (System.IO.File.Exists(path)) json = System.IO.File.ReadAllText(path); }
        catch (Exception) { /* bezet of weg: de standaard */ }
        (_contactMagnitude, _crashMagnitude) = ParseThresholds(json);
    }

    /// <summary>director.impact_min en impact_heavy uit de addon-instellingen; los te testen.</summary>
    public static (int Contact, int Crash) ParseThresholds(string? json)
    {
        int contact = ContactMagnitude, crash = CrashMagnitude;
        if (string.IsNullOrWhiteSpace(json)) return (contact, crash);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("director", out var d) && d.ValueKind == JsonValueKind.Object)
            {
                if (d.TryGetProperty("impact_min", out var min) && min.TryGetInt32(out var m) && m > 0) contact = m;
                if (d.TryGetProperty("impact_heavy", out var heavy) && heavy.TryGetInt32(out var h) && h > 0) crash = h;
            }
        }
        catch (JsonException) { /* half geschreven: de standaard tot de volgende keer */ }
        return (contact, Math.Max(crash, contact));
    }

    /// <summary>Wie de race director (pitcrew-addon) eruit zette: state.json, punten met kicked = true.</summary>
    private void ReadKicks()
    {
        try
        {
            var path = System.IO.Path.Combine(_install!, "lua_output", "pitcrew", "state.json");
            if (!System.IO.File.Exists(path)) return;
            using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array) return;
            foreach (var p in points.EnumerateArray())
            {
                if (!p.TryGetProperty("kicked", out var k) || k.ValueKind != JsonValueKind.True) continue;
                var name = p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (name.Length > 0 && _kicked.Add(name))
                    _commentary.PostServerEvent(new RaceCommentary.ServerEvent("kicked", name));
            }
        }
        catch (Exception) { /* half geschreven of weg: volgende ronde */ }
    }
}
