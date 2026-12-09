using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Services;

/// <summary>
/// Zet een sessie klaar op een lokale AMS2 Dedicated Server.
///
/// Dit is de enige weg die Reiza zelf ondersteunt om een race van buitenaf in
/// te richten. Het gedeelde geheugen van het spel is alleen-lezen, de
/// startparameters gaan over beeld en VR, en de opgeslagen kampioenschappen
/// zijn een dicht binair formaat. Wat er verder over de ronde gaat - een DLL
/// in het spelproces hangen en live geheugen beschrijven - staat los van de
/// licentie en breekt bij elke spelupdate; dat bouwen we niet.
///
/// De server leest server.cfg en biedt een HTTP-API op 127.0.0.1:9000. Daarvoor
/// moeten in server.cfg staan:
///
///     "enableHttpApi"    : true
///     "controlGameSetup" : true      // anders bepaalt de eerste speler de opzet
///
/// Zie de Dedicated Server User Guide van Reiza. Namen mogen in plaats van
/// nummers: "TrackId, VehicleModelId and VehicleClassId attributes can use
/// track/vehicle/class names instead of the numeric identifiers".
///
/// Wat deze klasse NIET doet: het spel starten of een sessie afdwingen op een
/// draaiend spel. Je zet de sessie klaar en sluit er zelf op aan via
/// Multiplayer.
/// </summary>
public sealed class Ams2DedicatedServer
{
    private readonly HttpClient _http;

    public Ams2DedicatedServer(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    }

    /// <summary>Adres van de server, standaard de lokale poort uit de handleiding.</summary>
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 9000;

    /// <summary>
    /// Beheerdersnaam en -wachtwoord uit server.cfg. Leeg laten mag: veel
    /// opstellingen geven een verzoek vanaf de eigen machine al beheerrechten.
    /// </summary>
    public string? User { get; set; }
    public string? Password { get; set; }

    private string BaseUrl => $"http://{Host}:{Port}";

    /// <summary>Wat er gebeurde, in bewoordingen die in het tabblad passen.</summary>
    public sealed record Outcome(bool Ok, string Message, string? Detail = null);

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, BaseUrl + path);
        if (!string.IsNullOrEmpty(User))
        {
            var raw = Encoding.UTF8.GetBytes($"{User}:{Password}");
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(raw));
        }
        return request;
    }

    /// <summary>Draait er een dedicated server, en praat hij met ons?</summary>
    public async Task<Outcome> PingAsync(CancellationToken token = default)
    {
        try
        {
            using var response = await _http.SendAsync(
                Request(HttpMethod.Get, "/api/version"), token);
            var body = await response.Content.ReadAsStringAsync(token);

            if (!response.IsSuccessStatusCode)
                return new Outcome(false, L.Get("ui.ded.status", (int)response.StatusCode), body);

            return new Outcome(true, L.Get("ui.ded.found"), body);
        }
        catch (Exception ex)
        {
            return new Outcome(false,
                L.Get("ui.ded.not_running", Host, Port), ex.Message);
        }
    }

    /// <summary>
    /// Zet de sessie klaar.
    ///
    /// set_attributes geldt voor de sessie die nu draait, set_next_attributes
    /// voor de volgende. Standaard de tweede: zolang de server op Idle staat -
    /// en dat is hij als je een ronde klaarzet - geeft de eerste een 400, want
    /// er is dan niets om aan te passen. Live nagemeten op build 1.
    /// </summary>
    public async Task<Outcome> ApplyAsync(IReadOnlyDictionary<string, string> attributes,
                                          bool nextSession = true,
                                          CancellationToken token = default)
    {
        if (attributes.Count == 0)
            return new Outcome(false, L.Get("ui.ded.nothing_to_set"));

        var endpoint = nextSession ? "/api/session/set_next_attributes"
                                   : "/api/session/set_attributes?copy_to_next=true&";
        // Elke sessie-attribuut moet als session_NAAM mee (zo doet de webtool van
        // de server het zelf). Zonder dat voorvoegsel antwoordt de server "ok" en
        // laat hij alles staan - daardoor leek set_next_attributes eerder niets te doen.
        var query = string.Join("&", attributes.Select(
            kv => $"{Uri.EscapeDataString(SessionKey(kv.Key))}={Uri.EscapeDataString(kv.Value)}"));
        if (nextSession) endpoint += "?";

        try
        {
            using var response = await _http.SendAsync(
                Request(HttpMethod.Get, endpoint + query), token);
            var body = await response.Content.ReadAsStringAsync(token);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                || response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                return new Outcome(false,
                    L.Get("ui.ded.need_admin"), body);
            }
            if (!response.IsSuccessStatusCode)
                return new Outcome(false, L.Get("ui.ded.status", (int)response.StatusCode), body);

            return new Outcome(true, L.Get("ui.ded.session_ready"), body);
        }
        catch (Exception ex)
        {
            return new Outcome(false, L.Get("ui.ded.session_failed"), ex.Message);
        }
    }

    /// <summary>
    /// De vlaggen die PitCrew zet. Flags is één getal, dus wat hier niet in
    /// staat gaat uit - vandaar dat de toestemmingen meegaan en niet alleen
    /// FILL_SESSION_WITH_AI. De klasse vastzetten (FORCE_SAME_VEHICLE_CLASS plus
    /// ServerControlsVehicleClass) doet de server niet zelf: dat doet alleen de
    /// rotatie-bibliotheek lib_rotate. Zie <see cref="RoundLocks"/>.
    /// Namen mogen; nagelopen tegen /api/list/flags/session.
    /// </summary>
    public const string DefaultFlags =
        "ALLOW_CUSTOM_VEHICLE_SETUP,ABS_ALLOWED,SC_ALLOWED,TCS_ALLOWED,"
        + "FILL_SESSION_WITH_AI,AUTO_START_ENGINE";

    /// <summary>
    /// Vertaalt een ronde uit de kalender naar sessie-attributen.
    ///
    /// Zonder netwerk, zodat dit te controleren is. Wat de server ervan maakt
    /// is aan de server: namen worden daar opgezocht, en TrackId/VehicleClassId
    /// zetten zelf de bijbehorende ServerControls-vlaggen - die horen we hier
    /// dus met rust te laten, zegt de handleiding met zoveel woorden.
    /// </summary>
    /// <param name="trackId">Sleutel of naam van het circuit, bijv. "Monza_2020".</param>
    /// <param name="vehicleClassId">Sleutel of naam van de klasse, bijv. "Carrera Cup".</param>
    /// <param name="aiDrivers">Aantal AI-coureurs dat mee moet doen.</param>
    /// <param name="raceLaps">Ronden voor de race; nul laat de serverinstelling staan.</param>
    /// <param name="practice">Vrije training, in minuten. Nul betekent: geen training.</param>
    /// <param name="qualifying">Kwalificatie, in minuten. Nul betekent: geen kwalificatie.</param>
    /// <param name="difficulty">AI-niveau 0-100, zoals OpponentDifficulty het wil.</param>
    public static Dictionary<string, string> BuildAttributes(
        string? trackId, string? vehicleClassId, int aiDrivers,
        int raceLaps, int practice, int qualifying, int difficulty = 50)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);

        void Set(string key, int value) =>
            attributes[key] = value.ToString(CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(trackId)) attributes["TrackId"] = trackId!;
        if (!string.IsNullOrWhiteSpace(vehicleClassId)) attributes["VehicleClassId"] = vehicleClassId!;

        // Eén mens plus de AI. GridSize moet groter zijn dan MaxPlayers, anders
        // is er geen plek waar de server AI in kan zetten - en OpponentDifficulty
        // doet alleen iets als dat zo staat én FILL_SESSION_WITH_AI aan is.
        var grid = Math.Clamp(aiDrivers + 1, 2, 32);
        Set("MaxPlayers", 1);
        Set("GridSize", grid);
        attributes["Flags"] = DefaultFlags;
        Set("OpponentDifficulty", Math.Clamp(difficulty, 0, 100));

        // Training en kwalificatie in minuten, de race in ronden - zo staat het
        // in de handleiding. Nul betekent: die sessie wordt niet gereden.
        Set("PracticeLength", Math.Max(practice, 0));
        Set("QualifyLength", Math.Max(qualifying, 0));
        if (raceLaps > 0) Set("RaceLength", raceLaps);

        return attributes;
    }

    /// <summary>
    /// Het schuifje van 1 tot 10 in het tabblad naar de 0-100 die de server wil.
    /// Niveau 1 wordt 10 en niveau 10 wordt 100 - onder de tien heeft de AI geen
    /// zinnig tempo meer.
    /// </summary>
    public static int DifficultyFromLevel(int level) => Math.Clamp(level, 1, 10) * 10;

    /// <summary>
    /// Haalt op welke circuits of klassen de server kent. Publiek endpoint, dus
    /// dit werkt ook zonder beheerrechten - handig om te zien of een naam uit
    /// onze catalogus er precies zo in staat voordat we hem opsturen.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListAsync(string what,
                                                       CancellationToken token = default)
    {
        try
        {
            using var response = await _http.SendAsync(
                Request(HttpMethod.Get, $"/api/list/{what}"), token);
            if (!response.IsSuccessStatusCode) return Array.Empty<string>();

            var body = await response.Content.ReadAsStringAsync(token);
            using var document = JsonDocument.Parse(body);
            return Harvest(document.RootElement).Distinct().ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>De lijstendpunten verschillen per serverbuild, dus verzamel elke
    /// "name" die erin voorkomt in plaats van één vorm aan te nemen.</summary>
    private static IEnumerable<string> Harvest(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("name") && property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(value)) yield return value!;
                    }
                    foreach (var nested in Harvest(property.Value)) yield return nested;
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    foreach (var nested in Harvest(item)) yield return nested;
                break;
        }
    }

    // ─── De sessie die je echt krijgt ─────────────────────────────────────

    /// <summary>
    /// Waar de dedicated server staat. Wordt afgeleid uit het draaiende proces,
    /// en anders uit de gebruikelijke Steam-map.
    /// </summary>
    public static string? FindInstallPath()
    {
        // Under Wine or Proton the process path is the loader's, so on Linux the Steam libraries decide.
        if (!OperatingSystem.IsWindows())
            return SteamLibrary.GameFolders(@"steamapps\common\Automobilista 2 - Dedicated Server")
                .FirstOrDefault(c => System.IO.File.Exists(System.IO.Path.Combine(c, "DedicatedServerCmd.exe")));

        try
        {
            var running = System.Diagnostics.Process.GetProcessesByName("DedicatedServerCmd")
                .Select(p => { try { return p.MainModule?.FileName; } catch { return null; } })
                .FirstOrDefault(f => !string.IsNullOrEmpty(f));
            if (running != null) return System.IO.Path.GetDirectoryName(running);
        }
        catch
        {
            // Het proces uitlezen mag mislukken; dan het pad hieronder.
        }

        foreach (var root in new[]
                 {
                     @"C:\Program Files (x86)\Steam\steamapps\common",
                     @"C:\Program Files\Steam\steamapps\common",
                 })
        {
            var candidate = System.IO.Path.Combine(root, "Automobilista 2 - Dedicated Server");
            if (System.IO.File.Exists(System.IO.Path.Combine(candidate, "DedicatedServerCmd.exe")))
                return candidate;
        }
        return null;
    }

    /// <summary>Naam naar nummer, voor banen en klassen. De publieke lijsten van
    /// de server zijn hiervoor de bron - die kent hij per definitie.</summary>
    public async Task<Dictionary<string, int>> ListIdsAsync(string what,
                                                            CancellationToken token = default)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var response = await _http.SendAsync(
                Request(HttpMethod.Get, $"/api/list/{what}"), token);
            if (!response.IsSuccessStatusCode) return map;

            var body = await response.Content.ReadAsStringAsync(token);
            using var document = JsonDocument.Parse(body);
            Collect(document.RootElement, map);
        }
        catch
        {
            // Geen lijst is geen ramp; de aanroeper ziet een lege map.
        }
        return map;
    }

    private static void Collect(JsonElement element, Dictionary<string, int> into)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            // Banen noemen het "id", klassen "value".
            if (element.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String)
            {
                foreach (var key in new[] { "id", "value" })
                {
                    if (element.TryGetProperty(key, out var id)
                        && id.ValueKind == JsonValueKind.Number
                        && id.TryGetInt32(out var number))
                    {
                        into[name.GetString()!] = number;
                        break;
                    }
                }
            }
            foreach (var property in element.EnumerateObject()) Collect(property.Value, into);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) Collect(item, into);
        }
    }

    /// <summary>
    /// Schrijft de ronde in sessionAttributes van server.cfg.
    ///
    /// Dit is wat er werkelijk toe doet, en dat bleek pas met een server ernaast:
    /// wie op een lege server inspringt krijgt de sessie die uit DIT blok wordt
    /// opgebouwd. set_attributes over de API geldt voor een lopende sessie en
    /// set_next_attributes voor de volgende - geen van beide raakt de race die je
    /// op dat moment inlaadt. Vandaar dat de baan eerder op Interlagos bleef staan.
    ///
    /// Alles gaat er als getal in. Namen mogen over de HTTP-API, maar server.cfg
    /// is een andere lezer; daar zorgden namen ervoor dat de server helemaal geen
    /// sessie meer aanbood - zonder een klacht in het log.
    /// </summary>
    public static Outcome WriteSessionAttributes(
        string configPath, int trackId, int vehicleClassId, int aiDrivers,
        int raceLaps, int practice, int qualifying, int difficulty)
    {
        try
        {
            if (!System.IO.File.Exists(configPath))
                return new Outcome(false, L.Get("ui.ded.no_cfg", configPath));

            var text = System.IO.File.ReadAllText(configPath);
            var start = text.IndexOf("sessionAttributes", StringComparison.Ordinal);
            if (start < 0)
                return new Outcome(false, L.Get("ui.ded.no_attr_block"));

            var end = text.IndexOf("\n}", start, StringComparison.Ordinal);
            if (end < 0) return new Outcome(false, L.Get("ui.ded.attr_unclosed"));
            end += 2;

            var body = text.Substring(start, end - start);

            // GridSize moet boven MaxPlayers liggen, anders vult de server geen AI
            // bij en wacht de lobby op mensen die niet komen.
            var seats = Math.Clamp(HumanSeats, 1, 30);
            var grid = Math.Clamp(aiDrivers + seats, seats + 1, 32);

            var wanted = new (string Key, string Value)[]
            {
                ("TrackId", trackId.ToString(CultureInfo.InvariantCulture)),
                ("VehicleClassId", vehicleClassId.ToString(CultureInfo.InvariantCulture)),
                ("MaxPlayers", seats.ToString(CultureInfo.InvariantCulture)),
                ("GridSize", grid.ToString(CultureInfo.InvariantCulture)),
                ("PracticeLength", Math.Max(practice, 0).ToString(CultureInfo.InvariantCulture)),
                ("QualifyLength", Math.Max(qualifying, 0).ToString(CultureInfo.InvariantCulture)),
                ("RaceLength", Math.Max(raceLaps, 1).ToString(CultureInfo.InvariantCulture)),
                ("OpponentDifficulty", Math.Clamp(difficulty, 0, 100).ToString(CultureInfo.InvariantCulture)),
            }.Concat(RoundLocks);

            foreach (var (key, value) in wanted)
            {
                // Tot het eind van de regel, niet tot de eerste komma: een waarde
                // kan er zelf een bevatten en dan blijft de rest staan.
                var pattern = new System.Text.RegularExpressions.Regex(
                    "^(\\s*\"" + key + "\"\\s*:\\s*).*$",
                    System.Text.RegularExpressions.RegexOptions.Multiline);
                body = pattern.IsMatch(body)
                    ? pattern.Replace(body, m => m.Groups[1].Value + value + ",", 1)
                    : body.TrimEnd('\n', '}', ' ').TrimEnd()
                      + $"\n    \"{key}\" : {value},\n}}";
            }

            // Een vastgezette auto overstemt de klasse; die hoort hier niet.
            body = System.Text.RegularExpressions.Regex.Replace(
                body, "\\n\\s*\"VehicleModelId\"\\s*:[^\\n]*", string.Empty);

            System.IO.File.WriteAllText(configPath, text[..start] + body + text[end..]);
            return new Outcome(true, L.Get("ui.ded.cfg_written"));
        }
        catch (Exception ex)
        {
            return new Outcome(false, L.Get("ui.ded.cfg_write_failed"), ex.Message);
        }
    }

    /// <summary>Hoeveel plekken er voor mensen vrij blijven. Meer dan een, want
    /// een server met één stoel blijkt niet in de lijst van het spel te komen.</summary>
    public const int HumanSeats = 4;

    /// <summary>Dezelfde vlaggen als DefaultFlags, maar als getal - dat is wat
    /// server.cfg wil.</summary>
    public const int DefaultFlagBits =
        8        // ALLOW_CUSTOM_VEHICLE_SETUP
        + 32     // ABS_ALLOWED
        + 64     // SC_ALLOWED
        + 128    // TCS_ALLOWED
        + 131072 // FILL_SESSION_WITH_AI
        + 524288;// AUTO_START_ENGINE

    /// <summary>FORCE_SAME_VEHICLE_CLASS: 512 volgens /api/list/flags/session (de
    /// commentaar in de voorbeeldconfig van de server noemt ten onrechte 1024; dat is
    /// FORCE_MULTI_VEHICLE_CLASS).</summary>
    public const int ForceSameVehicleClass = 512;

    /// <summary>
    /// Een kampioensronde is één circuit en één klasse, voor iedereen vast. Zonder
    /// ServerControlsTrack kan wie de lobby host het circuit nog wijzigen ("Players will
    /// be able to change this unless ServerControlsTrack is set to non-zero", zegt de
    /// server); de klasse hoort bij FORCE_SAME_VEHICLE_CLASS. Multiclass van de
    /// adminpagina gaat uit, anders rijdt de ronde met de klassen van daarvoor. Werkt
    /// alleen als de server de opzet bepaalt (controlGameSetup); anders negeert hij het.
    /// </summary>
    public static readonly (string Key, string Value)[] RoundLocks =
    {
        ("ServerControlsTrack", "1"),
        ("ServerControlsVehicleClass", "1"),
        ("ServerControlsVehicle", "0"),
        ("MultiClassSlots", "0"),
        ("Flags", (DefaultFlagBits | ForceSameVehicleClass).ToString(CultureInfo.InvariantCulture)),
    };

    /// <summary>
    /// Herstart de server, want server.cfg wordt alleen bij het opstarten gelezen.
    /// </summary>
    public static async Task<Outcome> RestartAsync(string installPath,
                                                   CancellationToken token = default)
    {
        // The server runs under Wine or Proton or on another machine, and how it was started is not ours to guess.
        if (!OperatingSystem.IsWindows()) return new Outcome(false, L.Get("ui.ded.restart_yourself"));

        // De PitCrew DS agent, als die er is: hij draait verhoogd en kan ook een verhoogd
        // gestarte server stoppen; de app zelf kan dat niet (Access denied, en dan mislukte
        // de tweede server die hij startte).
        if (await RestartViaAgentAsync(token) is { } viaAgent) return viaAgent;
        try
        {
            var exe = System.IO.Path.Combine(installPath, "DedicatedServerCmd.exe");
            if (!System.IO.File.Exists(exe))
                return new Outcome(false, L.Get("ui.ded.no_exe", installPath));

            foreach (var running in System.Diagnostics.Process.GetProcessesByName("DedicatedServerCmd"))
            {
                try { running.Kill(); running.WaitForExit(5000); }
                catch { /* al weg, of niet van ons */ }
            }
            await Task.Delay(1500, token);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = installPath,   // server.cfg wordt hiervandaan gelezen
                UseShellExecute = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Minimized,
            });

            // Steam-aanmelding duurt een seconde of tien.
            await Task.Delay(12000, token);
            return new Outcome(true, L.Get("ui.ded.restarted"));
        }
        catch (Exception ex)
        {
            return new Outcome(false, L.Get("ui.ded.restart_failed"), ex.Message);
        }
    }

    /// <summary>
    /// Herstart via de agent op deze pc (C:\ProgramData\PitCrew\ds-agent\config.json voor poort en token).
    /// Null als er geen agent is of hij niet antwoordt; dan doet de app het zelf.
    /// </summary>
    private static async Task<Outcome?> RestartViaAgentAsync(CancellationToken token)
    {
        try
        {
            var configPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PitCrew", "ds-agent", "config.json");
            if (!System.IO.File.Exists(configPath)) return null;
            using var doc = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(configPath, token));
            var secret = doc.RootElement.GetProperty("token").GetString();
            var port = doc.RootElement.TryGetProperty("port", out var p) ? p.GetInt32() : 9001;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/restart");
            request.Headers.Add("X-PitCrew-Token", secret);
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return null;
            // Steam-aanmelding en addons laden, zoals hieronder.
            await Task.Delay(12000, token);
            return new Outcome(true, L.Get("ui.ded.restarted"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>"TrackId" wordt "session_TrackId"; wat al een voorvoegsel heeft blijft staan.</summary>
    public static string SessionKey(string key) =>
        key.StartsWith("session_", StringComparison.Ordinal) ? key : "session_" + key;

    /// <summary>Idle, Allocating of Running; null als de server niet antwoordt.</summary>
    public async Task<string?> GetStateAsync(CancellationToken token = default)
    {
        try
        {
            using var response = await _http.SendAsync(
                Request(HttpMethod.Get, "/api/session/status"), token);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return doc.RootElement.GetProperty("response").GetProperty("state").GetString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// De TrackId die de server voor de volgende sessie klaar heeft staan, volgens
    /// de PitCrew-addon (lua_output/pitcrew/state.json, elke 5 s bijgewerkt).
    /// Null als de addon er niet is of het bestand niet te lezen is.
    /// </summary>
    public static int? ReadAddonNextTrack(string installPath)
    {
        try
        {
            var path = System.IO.Path.Combine(installPath, "lua_output", "pitcrew", "state.json");
            if (!System.IO.File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("next_attributes", out var next)
                   && next.TryGetProperty("TrackId", out var id) && id.ValueKind == JsonValueKind.Number
                ? id.GetInt32() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// De hele weg: namen omzetten naar nummers, in server.cfg schrijven, en de
    /// ronde via de HTTP-API klaarzetten. Alleen als de API het niet doet, wordt
    /// de server herstart om server.cfg te laten lezen.
    ///
    /// Zonder herstart, omdat een herstart iedereen op de server eruit gooit, en
    /// omdat een server die als beheerder draait niet door de app te stoppen is
    /// (dan startte er een tweede die meteen mislukte). server.cfg wordt toch
    /// geschreven, zodat een latere herstart dezelfde ronde houdt.
    /// </summary>
    public async Task<Outcome> PrepareRoundAsync(
        string trackKey, string vehicleClassName, int aiDrivers,
        int raceLaps, int practice, int qualifying, int difficulty,
        CancellationToken token = default)
    {
        var install = FindInstallPath();
        if (install == null)
            return new Outcome(false, L.Get("ui.ded.not_installed"));

        var tracks = await ListIdsAsync("tracks", token);
        var classes = await ListIdsAsync("vehicle_classes", token);
        if (tracks.Count == 0 || classes.Count == 0)
            return new Outcome(false,
                L.Get("ui.ded.no_lists"));

        if (!tracks.TryGetValue(trackKey, out var trackId))
            return new Outcome(false, L.Get("ui.ded.unknown_track", trackKey));
        if (!classes.TryGetValue(vehicleClassName, out var classId))
            return new Outcome(false, L.Get("ui.ded.unknown_class", vehicleClassName));

        var written = WriteSessionAttributes(
            System.IO.Path.Combine(install, "server.cfg"), trackId, classId,
            aiDrivers, raceLaps, practice, qualifying, difficulty);
        if (!written.Ok) return written;

        var applied = await ApplyRoundAsync(install, trackId, classId, aiDrivers, raceLaps,
                                            practice, qualifying, difficulty, token);
        if (applied.Ok) return applied;

        var restarted = await RestartAsync(install, token);
        if (!restarted.Ok) return restarted;

        return new Outcome(true, L.Get("ui.ded.round_ready"));
    }

    /// <summary>
    /// Dezelfde waarden als server.cfg, via de API: voor de volgende sessie, en
    /// als er al een lobby open staat ook voor die (set_attributes, copy_to_next).
    /// Met de addon wordt nagekeken of de server de baan echt overnam.
    /// </summary>
    private async Task<Outcome> ApplyRoundAsync(
        string install, int trackId, int classId, int aiDrivers, int raceLaps,
        int practice, int qualifying, int difficulty, CancellationToken token)
    {
        var state = await GetStateAsync(token);
        if (state == null) return new Outcome(false, L.Get("ui.ded.not_running", Host, Port));
        // Op een lege server verandert set_next_attributes niets (9 oktober nagemeten met de addon):
        // dan geldt server.cfg, en dat vraagt een herstart.
        if (state == "Idle") return new Outcome(false, L.Get("ui.ded.session_failed"), "idle: server.cfg + restart");

        var seats = Math.Clamp(HumanSeats, 1, 30);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TrackId"] = trackId.ToString(CultureInfo.InvariantCulture),
            ["VehicleClassId"] = classId.ToString(CultureInfo.InvariantCulture),
            ["MaxPlayers"] = seats.ToString(CultureInfo.InvariantCulture),
            ["GridSize"] = Math.Clamp(aiDrivers + seats, seats + 1, 32).ToString(CultureInfo.InvariantCulture),
            ["PracticeLength"] = Math.Max(practice, 0).ToString(CultureInfo.InvariantCulture),
            ["QualifyLength"] = Math.Max(qualifying, 0).ToString(CultureInfo.InvariantCulture),
            ["RaceLength"] = Math.Max(raceLaps, 1).ToString(CultureInfo.InvariantCulture),
            ["OpponentDifficulty"] = Math.Clamp(difficulty, 0, 100).ToString(CultureInfo.InvariantCulture),
        };
        foreach (var (key, value) in RoundLocks) attributes[key] = value;

        var next = await ApplyAsync(attributes, nextSession: true, token);
        if (!next.Ok) return next;
        if (state != "Idle")
        {
            // Een lobby staat al open: die moet het nu ook krijgen. In een lopende
            // race weigert de server dat; dan geldt het vanaf de volgende lobby.
            await ApplyAsync(attributes, nextSession: false, token);
        }

        // Nakijken via de addon, als die er is: hij schrijft elke 5 s wat er klaarstaat.
        if (ReadAddonNextTrack(install) is int)
        {
            for (var i = 0; i < 8; i++)
            {
                if (ReadAddonNextTrack(install) == trackId) return new Outcome(true, L.Get("ui.ded.round_ready"));
                await Task.Delay(1000, token);
            }
            return new Outcome(false, L.Get("ui.ded.session_failed"), "addon state.json shows another TrackId");
        }
        return new Outcome(true, L.Get("ui.ded.round_ready"));
    }
}
