// Offline test van de Assetto Corsa-koppeling.
//
// 1. De WebSocket-server (AcProximityServer) met een echte client ertegenaan: de
//    handdruk is met de hand geschreven, dus die moet bewezen worden.
// 2. Wat er van een bericht in DriftProximity terechtkomt, inclusief rommel.
// 3. Waar de app op deze pc terecht zou komen (alleen kijken, niets installeren).
using System.Net.WebSockets;
using System.Text;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Integrations.AssettoCorsa;

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "OK   " : "FAIL ") + what);
    if (!ok) failures++;
}
bool Near(float a, float b, float eps = 0.01f) => Math.Abs(a - b) <= eps;

// ─── 1. berichten lezen ───────────────────────────────────────────────────
const string sample = """
{"m":"PCA1","s":7,"wl":0.40,"wr":-1.00,"wn":0.40,"wb":-90.0,"oc":3,"og":2.50,
 "ob":80.0,"oh":5.0,"ocl":0.30,"os":18.00,"osl":30.0,"vw":1.90,"vl":4.40}
""";
Check(AcProximityServer.TryParse(sample, out var parsed), "PCA1-bericht gelezen");
Check(parsed.HasWall && Near(parsed.WallNearest, 0.40f) && Near(parsed.WallLeft, 0.40f),
    $"muur links op {parsed.WallNearest:F2} m");
Check(float.IsNaN(parsed.WallRight), "geen muur rechts (-1 wordt onbekend)");
Check(parsed.HasOther && parsed.OtherCount == 3 && Near(parsed.OtherGap, 2.50f)
      && Near(parsed.OtherSlipDeg, 30f) && Near(parsed.OtherSpeedKmh, 64.8f, 0.1f),
    $"andere auto op {parsed.OtherGap:F2} m, hoek {parsed.OtherSlipDeg:F0}, {parsed.OtherSpeedKmh:F1} km/h");

Check(!AcProximityServer.TryParse("{\"m\":\"XXXX\"}", out _), "ander label genegeerd");
Check(!AcProximityServer.TryParse("dit is geen json", out _), "rommel genegeerd");
Check(!AcProximityServer.TryParse("[1,2,3]", out _), "lijst in plaats van object genegeerd");
Check(AcProximityServer.TryParse("{\"m\":\"PCA1\"}", out var empty) && !empty.HasWall && !empty.HasOther,
    "bericht zonder velden: niets gemeten");
Check(!AcProximityServer.TryParse("{\"m\":12}", out _)
      && AcProximityServer.TryParse("{\"m\":\"PCA1\",\"wl\":\"bad\",\"wn\":1e300}", out var badTypes)
      && !badTypes.HasWall, "verkeerde JSON-types/floatoverflow blijven onbekend zonder exception");

// Optional source-labelled CSP extension, independent of focused-car proximity.
const string limits = """
{"m":"PCA1","s":8,"tl":{"v":1,"track":"monza","layout":"","car":"bmw_m3_e30",
 "physics":true,"active":true,"paused":false,"replay":false,"time":12.5,
 "wheelsOutside":2,"allowedTyresOut":-1,"penaltiesEnabled":false,"lapValid":false,
 "lapCuts":3,"lastLapCuts":1,"penaltyType":0,"penaltyParameter":0,
 "aiLeft":2.3,"aiRight":8.1,"bodySize":[1.76,1.37,4.35],"simFrame":73,
 "wheels":[{"contact":[1,2,3],"position":[1,2.3,3],"normal":[0,1,0],"outside":[1,0,0],
   "width":0.225,"radius":0.30445,"valid":false,"section":1,"origin":0,"pitlane":false,"grip":0.6},
   {},{"valid":true},{"valid":null}]}}
""";
Check(AcProximityServer.TryParse(sample, out _, out var legacyLimits) && legacyLimits == null,
    "oude PCA1 blijft geldig zonder verzonnen tracklimits");
Check(AcProximityServer.TryParse(limits, out _, out var parsedLimits) && parsedLimits is
    { Source: "AC.CSP", SourceVersion: "PCA1-TL1", LapValid: false, PenaltiesEnabled: false,
      AllowedTyresOut: -1, LapCuts: 3, Wheels.Length: 4 }, "CSP-bron, settings en expliciete false blijven behouden");
Check(parsedLimits?.Wheels[0].SurfaceValid == false && parsedLimits.Wheels[0].ContactPoint?[2] == 3
      && parsedLimits.Wheels[1].SurfaceValid == null && parsedLimits.Wheels[1].ContactPoint == null
      && parsedLimits.Wheels[3].SurfaceValid == null, "wielcontact en ongeldig tegenover onbekend onderscheiden");
Check(AcProximityServer.TryParse(limits.Replace("\"aiLeft\":2.3", "\"aiLeft\":-1")
    .Replace("[1,2,3]", "[1e300,2,3]").Replace("\"valid\":false", "\"valid\":\"false\""), out _, out var unknown)
    && unknown?.AiLeftM == null && unknown?.Wheels[0].ContactPoint == null
    && unknown?.Wheels[0].SurfaceValid == null, "negatieve onbekende AI-afstand en onjuiste/overlopende wielvelden worden null");
foreach (var rejected in new[]
{
    limits.Replace("\"physics\":true", "\"physics\":false"),
    limits.Replace("\"paused\":false", "\"paused\":true"),
    limits.Replace("\"replay\":false", "\"replay\":true"),
    limits.Replace("\"active\":true", "\"active\":false"),
    limits.Replace("\"time\":12.5", "\"time\":1e999"),
    limits.Replace("\"v\":1", "\"v\":2"),
    limits.Replace("\"layout\":\"\",", "")
})
    Check(AcProximityServer.TryParse(rejected, out _, out var rejectedLimits) && rejectedLimits == null,
        "ongeldige/beschikbaarheidloze extension verworpen; proximityprotocol blijft compatibel");

// ─── 2. de echte server met een echte client ──────────────────────────────
using var server = new AcProximityServer();
Check(server.Start(), $"poort {AcProximityServer.Port} geopend: {server.LastError ?? "ok"}");
Check(!server.IsConnected && !server.Proximity.HasWall, "nog niets ontvangen");

using var client = new ClientWebSocket();
await client.ConnectAsync(new Uri($"ws://127.0.0.1:{AcProximityServer.Port}/pitcrew"), CancellationToken.None);
Check(client.State == WebSocketState.Open, "WebSocket-handdruk geslaagd");

// PitCrew groet terug; daaraan ziet de app in AC dat de verbinding echt staat.
var hello = new byte[64];
var greeting = await client.ReceiveAsync(hello, CancellationToken.None);
Check(Encoding.UTF8.GetString(hello, 0, greeting.Count) == AcProximityServer.GreetingText,
    $"PitCrew groet terug: {Encoding.UTF8.GetString(hello, 0, greeting.Count)}");

async Task Send(string text)
{
    await client.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
    await Task.Delay(60);
}

await Send(sample);
Check(server.IsConnected && server.MessagesReceived == 1, $"bericht ontvangen ({server.MessagesReceived})");
var live = server.Proximity;
Check(live.HasWall && Near(live.WallNearest, 0.40f) && Near(live.OtherGap, 2.50f),
    $"meting doorgegeven: muur {live.WallNearest:F2} m, auto {live.OtherGap:F2} m");

// Rommel mag de laatste goede meting niet stukmaken.
await Send("{niet eens json");
Check(server.MessagesReceived == 1 && server.Proximity.HasWall, "rommel verandert niets");

// Een tweede bericht vervangt het eerste.
await Send(sample.Replace("\"wn\":0.40", "\"wn\":1.25").Replace("\"og\":2.50", "\"og\":-1.00"));
Check(Near(server.Proximity.WallNearest, 1.25f) && !server.Proximity.HasOther,
    $"nieuw bericht overschrijft: muur {server.Proximity.WallNearest:F2}, auto weg");

await Send(limits);
Check(server.TryGetTrackLimits(" MONZA ", "", "BMW_M3_E30", out var snapshot)
      && snapshot?.SourceTimeSeconds == 12.5 && snapshot.Wheels[0].SurfaceValid == false,
    "verse CSP-data matchen genormaliseerde native track/layout/car-ID's");
Check(!server.TryGetTrackLimits("monza", "osrw", "bmw_m3_e30", out _)
      && !server.TryGetTrackLimits("imola", "", "bmw_m3_e30", out _)
      && !server.TryGetTrackLimits("monza", "", "bmw m3 e30", out _)
      && !server.TryGetTrackLimits("monza", null, "bmw_m3_e30", out _),
    "andere track/layout/car of onbekende layout krijgt geen verkeerde grensdata");
snapshot!.Wheels[0].ContactPoint![0] = 999;
snapshot.Channels.Clear();
Check(server.TrackLimits?.Wheels[0].ContactPoint?[0] == 1
      && server.TrackLimits.Channels.ContainsKey("ac.csp.sim_frame"), "snapshotmutatie wijzigt servercache niet");

// A live socket repeating the same physics record is stale, even with new sequence IDs.
for (int i = 0; i < 11; i++) await Send(limits.Replace("\"s\":8", $"\"s\":{9+i}"));
Check(server.IsConnected && server.TrackLimits == null, "herhaalde physicsrecordtijd houdt tracklimits niet vers");
await Send(limits.Replace("12.5", "12.6").Replace("\"s\":8", "\"s\":30"));
Check(server.TrackLimits != null, "nieuwe physicstijd herstelt verse meting");
await Send(limits.Replace("\"paused\":false", "\"paused\":true"));
Check(server.TrackLimits == null, "pauze wist vorige tracklimits meteen");
await Send(limits);
await Send(sample);
Check(server.TrackLimits == null, "oude PCA1 zonder extension wist vorige tracklimits in plaats van ze te verversen");

// Geen berichten meer: na een halve seconde weet de app het niet meer.
await Task.Delay(700);
Check(!server.IsConnected && !server.Proximity.HasWall, "zonder verse berichten: niets gemeten");
Check(server.TrackLimits == null, "zonder verse berichten blijven tracklimits onbekend");

// Opnieuw verbinden werkt (spel herstart).
await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
using var second = new ClientWebSocket();
await second.ConnectAsync(new Uri($"ws://127.0.0.1:{AcProximityServer.Port}/pitcrew"), CancellationToken.None);
await second.SendAsync(Encoding.UTF8.GetBytes(sample), WebSocketMessageType.Text, true, CancellationToken.None);
await Task.Delay(60);
Check(server.Proximity.HasWall, "tweede verbinding werkt ook");
await second.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);

// Een gewoon HTTP-verzoek (geen WebSocket) mag de server niet omleggen.
using (var http = new HttpClient())
{
    try { await http.GetStringAsync($"http://127.0.0.1:{AcProximityServer.Port}/pitcrew"); }
    catch (HttpRequestException) { /* verwacht: geen HTTP-antwoord */ }
}
Check(server.Start(), "server draait nog na een kapot verzoek");

server.Stop();
Check(!server.IsListening && !server.Proximity.HasWall, "gestopt");

// ─── 3. installatie op deze pc (alleen kijken) ────────────────────────────
var game = AssettoCorsaIntegration.FindGameFolder();
Console.WriteLine($"     Assetto Corsa: {game ?? "niet gevonden"}");
if (game != null)
{
    Check(Directory.Exists(game) && File.Exists(Path.Combine(game, "acs.exe")), "AC-map klopt");
    Console.WriteLine($"     Custom Shaders Patch: {(AssettoCorsaIntegration.HasCsp(game) ? "ja" : "nee")}");
    Console.WriteLine($"     app zou komen in: {AssettoCorsaIntegration.AppFolder()}");
}
Console.WriteLine($"     toestand: {AssettoCorsaIntegration.GetState()}");

Console.WriteLine(failures == 0 ? "ALLES GOED" : $"{failures} MISLUKT");
return failures == 0 ? 0 : 1;
