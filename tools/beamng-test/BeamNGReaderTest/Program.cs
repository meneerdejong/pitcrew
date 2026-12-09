// Offline test van de BeamNG-koppeling.
//
// 1. Leest getStructDefinition uit pitcrew.lua en bouwt daaruit de pakketindeling. Zo
//    faalt de test als Lua en BeamNGPacket.cs uit elkaar lopen (volgorde of grootte).
// 2. Stuurt PCB2-pakketten over UDP naar de echte BeamNGUdpReader en controleert de
//    omzetting naar AMS2-assen, de afgeleide versnelling en gierrichting, het begin en
//    einde van een rit, en de metingen van de omgeving (muur en andere auto).
// 3. Controleert dat een oud PCB1-pakket nog gewoon gelezen wordt.
// 4. PCB4, de stand van het spel: een missie die laadt is geen rit, een rallyproef van het spel is
//    een proef met de tijd, afstand en lengte van het spel, en na de missie weer vrij rijden.
// 5. PCB5: de notitie van de navigator en het terugzetten bij een rallyproef, en een Time Trial met
//    de ronden en rondetijden van het spel.
// 6. PCB6: de schade bij andere auto's komt in het destructie-frame; zonder PCB6 is die onbekend (NaN).
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "OK   " : "FAIL ") + what);
    if (!ok) failures++;
}
bool Near(float a, float b, float eps = 0.05f) => Math.Abs(a - b) <= eps;

// ─── 1. indeling uit de Lua ───────────────────────────────────────────────
var luaPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "..", "..", "PitCrew.Services", "Integrations", "BeamNG", "pitcrew.lua"));
var lua = File.ReadAllText(luaPath);
var def = Regex.Match(lua, @"getStructDefinition\(\)\s*return \[\[(.*?)\]\]", RegexOptions.Singleline).Groups[1].Value;
var layout = new Dictionary<string, (int Offset, string Type, int Count)>();
int offset = 0;
foreach (var rawLine in def.Split('\n'))
{
    var line = Regex.Replace(rawLine, "//.*", "").Trim().TrimEnd(';');
    if (line.Length == 0) continue;
    var m = Regex.Match(line, @"^(char|float|int|unsigned)\s+(.+)$");
    if (!m.Success) throw new Exception("Onbekende regel in struct: " + line);
    foreach (var decl in m.Groups[2].Value.Split(','))
    {
        var d = Regex.Match(decl.Trim(), @"^(\w+)(?:\[(\d+)\])?$");
        int count = d.Groups[2].Success ? int.Parse(d.Groups[2].Value) : 1;
        int size = m.Groups[1].Value == "char" ? 1 : 4;
        layout[d.Groups[1].Value] = (offset, m.Groups[1].Value, count);
        offset += size * count;
    }
}
Check(offset == BeamNGPacket.SizeWithReplay,
    $"struct in pitcrew.lua is {offset} bytes, PCB8 size = {BeamNGPacket.SizeWithReplay}");
Check(layout["observationFlags"].Offset == BeamNGPacket.SizeWithDealt, "PCB1-6 prefix is unchanged at 700 bytes");
Check(layout["replayFlags"].Offset == BeamNGPacket.SizeWithObservations, "PCB1-7 prefix is unchanged at 912 bytes");

byte[] Build(Action<Action<string, object>> fill)
{
    var buf = new byte[offset];
    void Set(string name, object value)
    {
        var (o, type, count) = layout[name];
        switch (value)
        {
            // Tekstvelden houden ruimte voor de afsluitende nul, net als text() in de Lua;
            // het label is precies vier tekens zonder nul.
            case string s when name == "magic": Encoding.ASCII.GetBytes(s).AsSpan(0, 4).CopyTo(buf.AsSpan(o)); break;
            case string s: Encoding.UTF8.GetBytes(s).AsSpan(0, Math.Min(s.Length, count - 1)).CopyTo(buf.AsSpan(o)); break;
            case float f: BitConverter.TryWriteBytes(buf.AsSpan(o), f); break;
            case int i when type == "float": BitConverter.TryWriteBytes(buf.AsSpan(o), (float)i); break;
            case int i: BitConverter.TryWriteBytes(buf.AsSpan(o), i); break;
            case uint u: BitConverter.TryWriteBytes(buf.AsSpan(o), u); break;
            case float[] a: for (int k = 0; k < a.Length; k++) BitConverter.TryWriteBytes(buf.AsSpan(o + 4 * k), a[k]); break;
            default: throw new ArgumentException(name);
        }
    }
    fill(Set);
    return buf;
}

// Een auto op level "akagi": rijdt noordwaarts (+Y) en draait naar rechts (naar +X).
uint seq = 0;
byte[] Packet(float t, float headingRad, float speed, uint vehicleId = 7, string level = "akagi",
              float steering = 0.3f, float damage = 0f, bool magic = true,
              float wall = -1f, float otherGap = -1f, float otherSlip = 0f, float otherSpeed = 0f,
              string model = "200bx", string vehicleName = "Ibishu 200BX")
{
    var fwd = new[] { MathF.Sin(headingRad), MathF.Cos(headingRad), 0f };
    return Build(set =>
    {
        set("magic", magic ? "PCB2" : "XXXX");
        set("sequence", ++seq);
        set("simTime", t);
        set("vehicleId", vehicleId);
        set("vehicle", vehicleName);
        set("model", model);
        set("level", level);
        set("posX", 10f); set("posY", 20f); set("posZ", 3f);
        set("velX", fwd[0] * speed); set("velY", fwd[1] * speed); set("velZ", 0f);
        set("fwdX", fwd[0]); set("fwdY", fwd[1]); set("fwdZ", 0f);
        set("upX", 0f); set("upY", 0f); set("upZ", 1f);
        set("rpm", 6500f); set("maxRpm", 7500f); set("gear", 3);
        set("throttle", 0.8f); set("brake", 0f); set("clutch", 0f); set("handbrake", 0f); set("steering", steering);
        set("fuelRatio", 0.5f); set("fuelVolume", 20f); set("fuelCapacity", 40f);
        set("wheelspeed", speed); set("airspeed", speed);
        set("waterTemp", 90f); set("oilTemp", 100f);
        set("wheelAngularVelocity", new[] { 60f, 60f, 60f, 60f });
        set("wheelRadius", new[] { 0.3f, 0.3f, 0.3f, 0.3f });
        set("brakeTemp", new[] { 200f, 210f, 150f, 155f });
        set("flags", (uint)(1 | 4));
        set("damage", damage);
        set("wallLeft", wall); set("wallRight", -1f); set("wallNearest", wall); set("wallBearing", -90f);
        set("otherCount", otherGap >= 0 ? 1u : 0u);
        set("otherGap", otherGap); set("otherBearing", 80f); set("otherHeading", 5f);
        set("otherClosing", 0.5f); set("otherSpeed", otherSpeed); set("otherSlip", otherSlip);
        set("vehicleWidth", 1.8f); set("vehicleLength", 4.4f);
    });
}

// ─── 2. over UDP naar de echte lezer ──────────────────────────────────────
using var reader = new BeamNGUdpReader(() => true);
Check(reader.ReadTelemetry() == null && reader.LastConnectError == null, "poort 4580 geopend, nog geen rit");

using var sender = new UdpClient();
var target = new IPEndPoint(IPAddress.Loopback, BeamNGUdpReader.Port);
TelemetryData? Send(byte[] packet)
{
    sender.Send(packet, packet.Length, target);
    Thread.Sleep(30);
    return reader.ReadTelemetry();
}

var junk = Send(Packet(0.00f, 0f, 20f, magic: false));
Check(junk == null && !reader.IsConnected, "pakket zonder geldig label genegeerd");

// Rechtdoor, 20 m/s, level komt meteen mee.
var t = Send(Packet(0.00f, 0f, 20f))!;
Check(t != null && reader.IsConnected, "rit begonnen");
Check(t!.TrackName == "akagi" && t.CarName == "Ibishu 200BX" && t.CarClass == "200bx", $"level/voertuig: {t.TrackName} / {t.CarName}");
Check(t.GameState == GameState.IngamePlaying && t.SessionState == SessionState.Test, $"toestand: {t.GameState}/{t.SessionState}");
Check(!t.IsRacing, "geen rondegebonden coaching (IsRacing false)");
Check(Near(t.LocalVelocity[2], -20f) && Near(t.LocalVelocity[0], 0f), $"lokale snelheid rechtdoor: z={t.LocalVelocity[2]}");
Check(Near(t.Speed, 20f) && t.Gear == 3 && Near(t.RPM, 6500f), "snelheid, versnelling, toeren");
Check(Near(t.FuelLevel, 0.5f) && Near(t.FuelCapacity, 40f) && Near(t.FuelLiters, 20f), "brandstof");
Check(t.ABSActive && t.EngineActive, "ABS en motor");
Check(Near(t.Steering, 0.3f) && Near(t.Throttle, 0.8f), "invoer");
Check(Near(t.BrakeTemp[1], 210f), "remtemperatuur");

// Accelereren: 20 → 22 m/s in 0,1 s = 20 m/s² vooruit → AMS2 lokaal z negatief.
TelemetryData? a = null;
for (int i = 1; i <= 10; i++) a = Send(Packet(i * 0.01f, 0f, 20f + i * 0.2f));
Check(a!.LocalAcceleration[2] < -10f, $"optrekken geeft negatieve lokale z-versnelling: {a.LocalAcceleration[2]:F1}");

// Bocht naar rechts: heading neemt toe met 0,5 rad/s → AMS2 gierhoeksnelheid negatief.
TelemetryData? r = null;
float time = 0.10f, heading = 0f;
for (int i = 0; i < 30; i++)
{
    time += 0.0167f; heading += 0.5f * 0.0167f;
    r = Send(Packet(time, heading, 22f));
}
Check(Near(r!.AngularVelocity[1], -0.5f, 0.05f), $"rechtsaf gieren = negatief (AMS2): {r.AngularVelocity[1]:F3}");
// Middelpuntzoekend naar rechts → AMS2 lokaal x (links positief) negatief, zoals echte AMS2-data.
Check(r.LocalAcceleration[0] < -5f, $"zijwaartse versnelling in bocht rechts negatief: {r.LocalAcceleration[0]:F1}");
Check(r.LapDistance > 5f && r.CurrentLapTime > 0.4f, $"ritafstand/-tijd lopen op: {r.LapDistance:F1} m, {r.CurrentLapTime:F2} s");

// Schade neemt toe → botsing gemeld als LastCollisionMagnitude.
time += 0.0167f;
var hit = Send(Packet(time, heading, 22f, damage: 1500f));
Check(hit!.LastCollisionMagnitude >= 1500f, $"schadetoename als botsing: {hit.LastCollisionMagnitude}");

// Ander voertuig: eerst één afsluitend frame, daarna een nieuwe rit.
time += 0.0167f;
var switchFrame = Send(Packet(time, heading, 22f, vehicleId: 99));
Check(switchFrame!.GameState == GameState.FrontEnd, "voertuigwissel sluit de rit af (FrontEnd)");
var newRide = Send(Packet(time + 0.0167f, heading, 22f, vehicleId: 99));
Check(newRide!.GameState == GameState.IngamePlaying && newRide.CurrentLapTime < 0.1f, "nieuwe rit begint opnieuw bij 0");

// Uitstappen (lopen = BeamNG's "Unicycle"): de rit is voorbij en lopen is geen nieuwe rit.
var walkOut = Send(Packet(time + 0.03f, heading, 1.5f, vehicleId: 100, model: "unicycle", vehicleName: "Unicycle"));
Check(walkOut!.GameState == GameState.FrontEnd, "uitstappen sluit de rit af");
Check(Send(Packet(time + 0.05f, heading, 1.5f, vehicleId: 100, model: "unicycle", vehicleName: "Unicycle")) == null,
    "lopen is geen rit (geen sessie, geen Carlo)");
var backIn = Send(Packet(time + 0.07f, heading, 22f, vehicleId: 99));
Check(backIn!.GameState == GameState.IngamePlaying, "weer instappen: nieuwe rit");

// Level nog onbekend: rit krijgt pas na 3 s een algemene naam.
var blank = Send(Packet(0f, 0f, 10f, vehicleId: 5, level: ""));
Check(blank!.GameState == GameState.FrontEnd, "wissel naar voertuig 5 sluit rit af");
var early = Send(Packet(0.02f, 0f, 10f, vehicleId: 5, level: ""));
Check(early!.TrackName == "", "zonder level: eerst geen baannaam (sessie wacht)");
var late = Send(Packet(3.5f, 0f, 10f, vehicleId: 5, level: ""));
Check(late!.TrackName == "beamng", $"na 3 s algemene naam: '{late.TrackName}'");

// NaN uit het spel mag niet doorlekken.
var nanPacket = Packet(3.6f, 0f, 10f, vehicleId: 5, level: "");
BitConverter.TryWriteBytes(nanPacket.AsSpan(layout["rpm"].Offset), float.NaN);
var nan = Send(nanPacket);
Check(nan!.RPM == 0f, "NaN wordt 0");

// ─── 3. omgeving ──────────────────────────────────────────────────────────
Send(Packet(3.7f, 0f, 10f, vehicleId: 5, level: "", wall: 0.4f, otherGap: 2.5f, otherSlip: 30f, otherSpeed: 18f));
var prox = reader.Proximity;
Check(reader.ProtocolVersion == 2, $"koppeling meldt zich als versie {reader.ProtocolVersion}");
Check(prox.HasWall && Near(prox.WallNearest, 0.4f) && Near(prox.WallBearingDeg, -90f),
    $"muur links op {prox.WallNearest:F2} m, richting {prox.WallBearingDeg:F0}");
Check(float.IsNaN(prox.WallRight), "geen muur rechts gemeten (-1 wordt onbekend)");
Check(prox.HasOther && prox.OtherCount == 1 && Near(prox.OtherGap, 2.5f)
      && Near(prox.OtherSlipDeg, 30f) && Near(prox.OtherSpeedKmh, 64.8f, 0.2f),
    $"andere auto op {prox.OtherGap:F2} m, hoek {prox.OtherSlipDeg:F0}, {prox.OtherSpeedKmh:F1} km/h");

// Een oude koppeling (PCB1, 308 bytes) moet gewoon blijven werken, zonder metingen.
var legacy = Packet(3.8f, 0f, 10f, vehicleId: 5, level: "", wall: 0.4f, otherGap: 2.5f)
    .AsSpan(0, BeamNGPacket.Size).ToArray();
Encoding.ASCII.GetBytes("PCB1").CopyTo(legacy.AsSpan(0));
var oldFrame = Send(legacy);
Check(oldFrame != null && oldFrame.GameState == GameState.IngamePlaying, "PCB1-pakket nog steeds gelezen");
Check(reader.ProtocolVersion == 1 && !reader.Proximity.HasWall && !reader.Proximity.HasOther,
    "PCB1 levert geen metingen (bonus blijft nul)");

// ─── 4. de stand van het spel (PCB4) ──────────────────────────────────────
byte[] Game(byte[] packet, string mission, uint flags, float time = 0f, float distance = 0f, float length = 0f)
{
    void Text(string name, string value)
    {
        var (o, _, count) = layout[name];
        packet.AsSpan(o, count).Clear();
        Encoding.UTF8.GetBytes(value).AsSpan(0, Math.Min(value.Length, count - 1)).CopyTo(packet.AsSpan(o));
    }
    Encoding.ASCII.GetBytes("PCB4").CopyTo(packet.AsSpan(0));
    Text("missionId", mission);
    Text("missionType", mission.Length > 0 ? "rallyStage" : "");
    Text("missionName", mission.Length > 0 ? "SS Backroads Stage" : "");
    BitConverter.TryWriteBytes(packet.AsSpan(layout["gameFlags"].Offset), flags);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["stageTime"].Offset), time);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["stageDistance"].Offset), distance);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["stageLength"].Offset), length);
    return packet;
}
const string Backroads = "east_coast_usa/rallyStage/001-backroads";

byte[] Race(byte[] packet, uint raceFlags, uint laps = 0, uint lapCount = 0, float lapTime = 0f, float lastLap = 0f,
            string pacenote = "", uint noteSerial = 0, uint recoveries = 0)
{
    Encoding.ASCII.GetBytes("PCB5").CopyTo(packet.AsSpan(0));
    BitConverter.TryWriteBytes(packet.AsSpan(layout["recoveries"].Offset), recoveries);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["lapTime"].Offset), lapTime);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["lastLapTime"].Offset), lastLap);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["lapsCompleted"].Offset), laps);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["lapCount"].Offset), lapCount);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["raceFlags"].Offset), raceFlags);
    var (o, _, count) = layout["pacenote"];
    packet.AsSpan(o, count).Clear();
    Encoding.UTF8.GetBytes(pacenote).AsSpan(0, Math.Min(pacenote.Length, count - 1)).CopyTo(packet.AsSpan(o));
    BitConverter.TryWriteBytes(packet.AsSpan(layout["pacenoteSerial"].Offset), noteSerial);
    return packet;
}

// De missie start terwijl er vrij gereden wordt: de rit is voorbij, en het laden is geen rit.
var loading = Send(Game(Packet(3.9f, 0f, 0f, vehicleId: 5, level: ""), "", 2));
Check(loading!.GameState == GameState.FrontEnd, "missie laadt: de lopende rit wordt afgesloten");
Check(Send(Game(Packet(4.0f, 0f, 0f, vehicleId: 12, level: "east_coast_usa"), "", 2)) == null,
    "missie laadt nog: geen rit (geen sessie, geen intro)");

// Op de start: de proef is bekend, de klok loopt nog niet.
var ready = Send(Game(Packet(0.1f, 0f, 0f, vehicleId: 12, level: "east_coast_usa"), Backroads, 1 | 4, 0f, 0f, 5400f))!;
Check(ready.GameState == GameState.IngamePlaying && ready.SessionState == SessionState.TimeAttack
      && ready.TrackName == "SS Backroads Stage" && Near(ready.TrackLength, 5400f),
    $"rallyproef: {ready.SessionState}, '{ready.TrackName}', {ready.TrackLength:F0} m");
Check(reader.TimesStages && reader.ProtocolVersion == 4 && reader.MissionId == Backroads, "het spel timet de proef (PCB4)");
Check(ready.CurrentLapTime == 0f && ready.LapsCompleted == 0, "op de start: klok op nul");

var running = Send(Game(Packet(80f, 0f, 25f, vehicleId: 12, level: "east_coast_usa"), Backroads, 1 | 4 | 8, 83.4f, 1350f, 5400f))!;
Check(Near(running.CurrentLapTime, 83.4f) && Near(running.LapDistance, 1350f) && running.LapsCompleted == 0,
    $"onderweg: {running.CurrentLapTime:F1} s, {running.LapDistance:F0} m (tijd en afstand van het spel)");

var called = Send(Race(Game(Packet(120f, 0f, 0f, vehicleId: 12, level: "east_coast_usa"), Backroads, 1 | 4 | 8, 124.0f, 2100f, 5400f),
    1 | 8, pacenote: "left 4 tightens", noteSerial: 18, recoveries: 1))!;
Check(reader.ProtocolVersion == 5 && reader.LastPacenote == "left 4 tightens" && reader.Recoveries == 1 && !reader.InGameRace,
    $"PCB5 op de proef: notitie '{reader.LastPacenote}', {reader.Recoveries}x teruggezet, geen losse race");
Check(called.SessionState == SessionState.TimeAttack && Near(called.CurrentLapTime, 124.0f), "de proef gaat voor op de race eronder");

var finished = Send(Game(Packet(330f, 0f, 20f, vehicleId: 12, level: "east_coast_usa"), Backroads, 1 | 4 | 16, 326.0f, 5400f, 5400f))!;
Check(finished.LapsCompleted == 1 && Near(finished.LastLapTime, 326.0f) && Near(finished.CurrentLapTime, 326.0f),
    $"uitgereden: eindtijd {finished.LastLapTime:F1} s");

// Terug naar vrij rijden (zelfde auto): de missie is voorbij, dus de rit ook; daarna weer "Test".
var afterMission = Send(Game(Packet(331f, 0f, 5f, vehicleId: 12, level: "east_coast_usa"), "", 0));
Check(afterMission!.GameState == GameState.FrontEnd, "missie voorbij: de proefrit wordt afgesloten");
var freeRoam = Send(Game(Packet(331.1f, 0f, 5f, vehicleId: 12, level: "east_coast_usa"), "", 0))!;
Check(freeRoam.SessionState == SessionState.Test && freeRoam.TrackName == "east_coast_usa" && !reader.TimesStages,
    $"weer vrij rijden: {freeRoam.SessionState}, '{freeRoam.TrackName}', het spel timet niets");

// ─── 5. Time Trial (PCB5): ronden van het spel ────────────────────────────
const string Loop = "utah/timeTrial/002-loop";
byte[] Lap(float simTime, uint laps, float lapTime, float lastLap, float speed = 20f) =>
    Race(Game(Packet(simTime, 0f, speed, vehicleId: 12, level: "utah"), Loop, 1), 1 | 2 | 8, laps, 3, lapTime, lastLap);
Check(Send(Lap(500f, 0, 0f, 0f))!.GameState == GameState.FrontEnd, "andere missie (Time Trial): de rit wisselt");
var lap1 = Send(Lap(500.25f, 0, 1.0f, 0f))!;
Check(lap1.SessionState == SessionState.TimeAttack && reader.InGameRace && !reader.TimesStages && lap1.LapsInEvent == 3
      && Near(lap1.CurrentLapTime, 1.0f) && lap1.LapsCompleted == 0 && lap1.LastLapTime < 0,
    $"Time Trial: {lap1.SessionState}, ronde {lap1.CurrentLap}/{lap1.LapsInEvent}, {lap1.CurrentLapTime:F1} s");
TelemetryData lapFrame = lap1;
for (int i = 1; i <= 40; i++) lapFrame = Send(Lap(500.25f + i * 0.25f, 0, 1.0f + i * 0.25f, 0f))!;   // 10 s op 20 m/s
float lapOneDistance = lapFrame.LapDistance;
var lap2 = Send(Lap(510.5f, 1, 0.1f, 11.1f))!;
Check(lap2.LapsCompleted == 1 && Near(lap2.LastLapTime, 11.1f) && Near(lap2.CurrentLapTime, 0.1f),
    $"ronde 1 klaar: {lap2.LastLapTime:F1} s van het spel");
Check(Near(lap2.TrackLength, lapOneDistance, 10f) && lap2.TrackLength > 150f && lap2.LapDistance < 10f,
    $"rondelengte gemeten: {lap2.TrackLength:F0} m (ronde 1 reed {lapOneDistance:F0} m), afstand begint opnieuw ({lap2.LapDistance:F1} m)");

// ─── 6. schade bij andere auto's (PCB6) ──────────────────────────────────
byte[] Dealt(byte[] packet, float dealt, uint hit, uint wrecked)
{
    Encoding.ASCII.GetBytes("PCB6").CopyTo(packet.AsSpan(0));
    BitConverter.TryWriteBytes(packet.AsSpan(layout["damageDealt"].Offset), dealt);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["carsHit"].Offset), hit);
    BitConverter.TryWriteBytes(packet.AsSpan(layout["carsWrecked"].Offset), wrecked);
    return packet;
}
Check(reader.Stunt is { } before && float.IsNaN(before.DamageDealt), "PCB5: schade bij anderen onbekend (NaN)");
Send(Dealt(Lap(511f, 1, 0.6f, 11.1f), 12345f, 3, 1));
Check(reader.ProtocolVersion == 6 && reader.Stunt is { } st && st.DamageDealt == 12345f && st.CarsWrecked == 1,
    $"PCB6: schade bij anderen {reader.Stunt?.DamageDealt:F0}, total loss {reader.Stunt?.CarsWrecked}");

// PCB7 appends observations; availability must survive absent/NaN data and old packets.
var observed = Dealt(Lap(511.1f, 1, 0.7f, 11.1f), 12345f, 3, 1);
Encoding.ASCII.GetBytes("PCB7").CopyTo(observed.AsSpan());
void WriteInt(string field, int value, int index = 0) => BitConverter.TryWriteBytes(observed.AsSpan(layout[field].Offset + index * 4), value);
void WriteFloat(string field, float value, int index = 0) => BitConverter.TryWriteBytes(observed.AsSpan(layout[field].Offset + index * 4), value);
WriteInt("observationFlags", 1 | 4 | 8); WriteFloat("measuredBodyWidthM", 1.85f); WriteFloat("measuredBodyLengthM", 4.4f);
WriteInt("nativeWheelCount", 6); WriteInt("nativeOnRoad", 0); WriteInt("nativeInvalidLap", -1); WriteInt("nativePlacement", 2); WriteInt("nativeSegment", 12);
WriteFloat("gameObservationAgeS", .1f);
WriteInt("wheelObservationFlags", 1 | 2 | 4 | 8 | 512 | 1024, 0);
WriteInt("contactMaterial1Raw", -1, 0); WriteInt("contactMaterial2Raw", 4, 0);
WriteFloat("dynamicRadiusM", .31f, 0); WriteFloat("tyreWidthM", .23f, 0); WriteFloat("nativeWheelLoadN", 0, 0);
WriteInt("wheelObservationFlags", 1 | 4 | 8 | 512, 1); WriteFloat("dynamicRadiusM", float.NaN, 1); WriteFloat("tyreWidthM", float.PositiveInfinity, 1); WriteFloat("nativeWheelLoadN", float.NaN, 1);
WriteFloat("dynamicRadiusM", .4f, 2); // no availability bit: this is not an observation
var parsed7 = BeamNGPacket.TryParse(observed)!;
Check(parsed7.Version == 7 && parsed7.CarsWrecked == 1 && parsed7.DamageDealt == 12345f, "PCB7 preserves PCB6 prefix offsets");
Check(parsed7.MeasuredBodyWidthM == 1.85f && parsed7.MeasuredBodyLengthM == null && parsed7.NativeWheelCount == 6, "PCB7 measured bounds stay separate from fallback dimensions and extra wheel count");
Check(parsed7.DynamicRadiusM[0] == .31f && parsed7.DynamicRadiusM[1] == null && parsed7.DynamicRadiusM[2] == null && parsed7.TyreWidthM[1] == null, "PCB7 nonfinite and unavailable optional values remain unknown");
var track7 = parsed7.ToTrackLimits();
Check(track7.Wheels[0].ContactMaterialId1 == null && track7.Wheels[0].ContactMaterialId2 == 4 && track7.Wheels[0].Channels["beamng.raw.contact_material_id1"] == -1, "PCB7 retains material pair and raw negative sentinel without inventing material");
Check(track7.Wheels[0].InContact == false && track7.Wheels[1].InContact == null && track7.Wheels[0].SurfaceValid == null && track7.LapValid == null, "zero load is measured no-contact; absent load/legality stay unknown");
Check(track7.Source == "BeamNG.PCB7" && track7.TrackId == "utah" && track7.LayoutId == Loop && track7.Channels["beamng.race.is_on_road"] == 0, "PCB7 source, mission identity and diagnostic road state retained");
Check(BeamNGPacket.TryParse(observed.AsSpan(0, BeamNGPacket.SizeWithObservations - 1)) == null, "truncated PCB7 rejected");
foreach (var (version, size) in new[] { (1, 308), (2, 360), (3, 432), (4, 596), (5, 688), (6, 700) })
{
    var legacyPacket7 = observed[..size]; Encoding.ASCII.GetBytes($"PCB{version}").CopyTo(legacyPacket7.AsSpan());
    var parsedLegacy = BeamNGPacket.TryParse(legacyPacket7);
    Check(parsedLegacy?.Version == version && parsedLegacy.MeasuredBodyWidthM == null && parsedLegacy.ContactMaterial1Raw == null,
        $"PCB{version} original-length packet accepted; PCB7-only fields unavailable");
}
var frame7 = Send(observed)!;
Check(reader.ProtocolVersion == 7 && frame7.TrackLimits?.Wheels[0].WidthM is > .22 and < .24, "PCB7 observations reach live telemetry mapper");
// Grip per wheel (26 October 2026): the load in N and the sideways sliding speed made a slip angle against the car's speed
var gripPacket = observed.ToArray();
for (int w = 0; w < 4; w++)
{
    BitConverter.TryWriteBytes(gripPacket.AsSpan(layout["wheelObservationFlags"].Offset + w * 4), 1 | 64 | 512);
    BitConverter.TryWriteBytes(gripPacket.AsSpan(layout["lateralSlipRaw"].Offset + w * 4), w == 0 ? 2f : 0f);
    BitConverter.TryWriteBytes(gripPacket.AsSpan(layout["nativeWheelLoadN"].Offset + w * 4), 3500f + w);
}
var gripFrame = Send(gripPacket)!;
Check(gripFrame.TyreLoad is [3500, 3501, 3502, 3503] && gripFrame.TyreSlipAngle is { } bngSlip && gripFrame.Speed > 5
    && MathF.Abs(bngSlip[0] - MathF.Atan2(2f, gripFrame.Speed) * 180f / MathF.PI) < 0.5f && bngSlip[1] == 0
    && gripFrame.TyreCamber == null && float.IsNaN(gripFrame.SteeringShaftTorque),
    $"BeamNG grip per wheel: load {string.Join("/", gripFrame.TyreLoad ?? [])}, slip angle {gripFrame.TyreSlipAngle?[0]:F2} at {gripFrame.Speed:F1} m/s; no camber or steering torque");

// PCB8 is append-only native replay evidence. A race clock/mission from live gameplay must not leak into playback.
var replayed = observed.ToArray(); Encoding.ASCII.GetBytes("PCB8").CopyTo(replayed.AsSpan());
void ReplayInt(string field, uint value) => BitConverter.TryWriteBytes(replayed.AsSpan(layout[field].Offset), value);
void ReplayFloat(string field, float value) => BitConverter.TryWriteBytes(replayed.AsSpan(layout[field].Offset), value);
ReplayInt("replayFlags", 1 | 2 | 8 | 16 | 32); ReplayFloat("replayPositionSeconds", 12.5f); ReplayFloat("replaySpeed", 2);
ReplayInt("replaySerial", 3); ReplayInt("replayFocusVehicleId", parsed7.VehicleId);
var parsed8 = BeamNGPacket.TryParse(replayed)!;
Check(parsed8.Version == 8 && parsed8.ReplayActive == true && parsed8.ReplayPaused == false
    && parsed8.ReplayPositionSeconds == 12.5f && parsed8.ReplayPlaybackSpeed == 2 && parsed8.ReplaySerial == 3,
    "PCB8 reads native replay mode, image clock, speed and opaque clip serial");
var frame8 = Send(replayed)!;
Check(frame8.GameState == GameState.IngameReplay && frame8.SessionState == SessionState.Test
    && frame8.Replay is { Active: true, PositionSeconds: 12.5, PlaybackSpeed: 2, VehicleTelemetryAvailable: true,
        InputsAvailable: false, WheelTelemetryAvailable: false, FieldAvailable: false, TimelineId: "beamng-replay:3" },
    "native BeamNG playback reaches the replay route without inventing recorded inputs or a race field");
Check(!reader.TimesStages && !reader.InGameRace && reader.LastPacenote == "",
    "live mission and co-driver state are not described as part of a replay");
ReplayInt("replayFlags", 1 | 2 | 4 | 8 | 16 | 32);
Check(Send(replayed)?.GameState == GameState.IngamePaused, "native paused replay remains explicitly paused");
ReplayInt("replayFlags", 1 | 2 | 8 | 16 | 32); ReplayFloat("replayPositionSeconds", float.NaN); ReplayFloat("replaySpeed", float.PositiveInfinity);
parsed8 = BeamNGPacket.TryParse(replayed)!;
Check(parsed8.ReplayPositionSeconds == null && parsed8.ReplayPlaybackSpeed == null, "nonfinite native replay clock/speed stay unknown");
ReplayInt("replayFlags", 0); ReplayFloat("replayPositionSeconds", 99); ReplayFloat("replaySpeed", 2);
Check(BeamNGPacket.TryParse(replayed) is { ReplayActive: null, ReplayPositionSeconds: null, ReplayPlaybackSpeed: null },
    "absent replay availability never turns packet zeroes or stale values into live/replay evidence");
Check(BeamNGPacket.TryParse(replayed.AsSpan(0, BeamNGPacket.SizeWithReplay - 1)) == null, "truncated PCB8 rejected");
Check(BeamNGPacket.TryParse(replayed.AsSpan(0, BeamNGPacket.SizeWithObservations)) == null, "PCB8 cannot claim replay fields from a PCB7-length packet");

// Stilte: na 2 s één afsluitend frame, daarna niets.
Thread.Sleep(2100);
var end = reader.ReadTelemetry();
Check(end != null && end.GameState == GameState.FrontEnd && !reader.IsConnected, "stilte sluit de rit af");
Check(!reader.Proximity.HasWall && !reader.Proximity.HasOther, "na de rit is er niets meer gemeten");
Check(reader.ReadTelemetry() == null, "daarna geen frames meer");

// Poort bezet: tweede lezer meldt dat netjes.
using var second = new BeamNGUdpReader(() => true);
Check(second.ReadTelemetry() == null && second.LastConnectError != null, $"poort bezet gemeld: {second.LastConnectError}");

Console.WriteLine(failures == 0 ? "ALLES GOED" : $"{failures} MISLUKT");
return failures == 0 ? 0 : 1;
