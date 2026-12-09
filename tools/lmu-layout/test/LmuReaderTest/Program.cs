// Offline test: start fake_lmu.exe (vult LMU_Data via de echte SDK-structs) en laat
// de echte LMUSharedMemoryReader erop los. Elke waarde hieronder staat in fake_lmu.cpp.
using System.Diagnostics;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

int parserFailures = ParserChecks.Run();
if (args.SequenceEqual(new[] { "--parser-only" })) return parserFailures == 0 ? 0 : 1;

if (args.Length < 1)
{
    Console.WriteLine("Gebruik: LmuReaderTest <pad naar fake_lmu.exe>");
    return 2;
}

var failures = parserFailures;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "OK   " : "FAIL ") + what);
    if (!ok) failures++;
}
bool Near(float a, float b, float eps = 0.01f) => Math.Abs(a - b) <= eps;

var fake = Process.Start(new ProcessStartInfo(args[0], "6")
{
    RedirectStandardOutput = true,
    UseShellExecute = false
})!;
var output = new List<string>();
var ready = new TaskCompletionSource();
var released = new TaskCompletionSource();
fake.OutputDataReceived += (_, e) =>
{
    if (e.Data == null) return;
    lock (output) output.Add(e.Data);
    if (e.Data == "ready") ready.TrySetResult();
    if (e.Data == "released") released.TrySetResult();
};
fake.BeginOutputReadLine();
if (!ready.Task.Wait(5000)) { Console.WriteLine("FAIL fake_lmu start niet"); fake.Kill(); return 1; }

var gameRunning = true;
using var reader = new LMUSharedMemoryReader(() => gameRunning);

var t = reader.ReadTelemetry();
Check(t != null && reader.IsConnected, "verbonden en eerste frame gelezen");
if (t == null) { fake.Kill(); return 1; }

// Sessie en toestand
Check(t.TrackName == "Circuit de la Sarthe", $"baan: {t.TrackName}");
Check(Near(t.TrackLength, 13626f), $"baanlengte: {t.TrackLength}");
Check(t.GameState == GameState.IngamePlaying, $"GameState: {t.GameState}");
Check(t.SessionState == SessionState.Race, $"SessionState: {t.SessionState}");
Check(t.RaceState == RaceState.Racing, $"RaceState: {t.RaceState}");
Check(t.LapsInEvent == 0, $"race op tijd → LapsInEvent 0: {t.LapsInEvent}");
Check(t.Version == 4150, $"gameVersion: {t.Version}");

// Speler: scoring-index 1, telemetrie-index 2 (bewust verschillend)
Check(t.CarName == "Toyota GR010", $"auto (model): {t.CarName}");
Check(t.CarClass == "Hypercar", $"klasse: {t.CarClass}");
Check(t.PlayerName == "Andre", $"speler: {t.PlayerName}");
Check(t.Position == 2, $"positie: {t.Position}");
Check(t.LapsCompleted == 5 && t.CurrentLap == 6, $"ronden: {t.LapsCompleted}/{t.CurrentLap}");
Check(Near(t.LapDistance, 4321.5f), $"afstand in ronde (m): {t.LapDistance}");
Check(t.CurrentSector == 1, $"sector (0-based, pitbit weg): {t.CurrentSector}");
Check(t.LapInvalidated, "ronde ongeldig");
Check(t.TrackLimits is { LapValid: false, LimitSteps: 23, StepsPerPenalty: 50, StepsPerPoint: 10, NumPenalties: 2 },
    "tracklimitstappen/schalen en openstaande straffen uit echte SDK-structs");
Check(t.TrackLimits is { PathLateralM: -3.25, TrackEdgeM: -5.5 }, "benaderende pad/randwaarden behouden hun teken");
Check(t.TrackLimits?.Wheels[0] is { SurfaceType: 2, SurfaceName: "GRAS", RadiusM: 0.33, SurfaceValid: null, ContactPoint: null },
    "raw wielmateriaal/radius zonder verzonnen geldige grens of wereldcontactpunt");
Check(t.TrackLimits?.Wheels[0].Channels["mLateralForce"] == 1234.5 && t.TrackLimits.Channels["TelemInfoV01.mRegen"] == 45.5,
    "double wielkracht en float regen uit SDK");
Check(t.HighestFlag == FlagColour.Blue, $"vlag: {t.HighestFlag}");

// Tijden (rF2 cumulatief → per sector)
Check(Near(t.BestLapTime, 210.5f) && Near(t.LastLapTime, 212.25f), $"beste/laatste: {t.BestLapTime}/{t.LastLapTime}");
Check(Near(t.CurrentLapTime, 40f, 0.5f), $"huidige rondetijd ≈ 40: {t.CurrentLapTime}");
Check(Near(t.Sector1Time, 35f) && Near(t.Sector2Time, 65f) && Near(t.Sector3Time, 72.25f),
    $"sectoren: {t.Sector1Time}/{t.Sector2Time}/{t.Sector3Time}");
Check(Near(t.FastestSector1, 34f) && Near(t.FastestSector2, 64f) && Near(t.FastestSector3, 112.5f),
    $"snelste sectoren: {t.FastestSector1}/{t.FastestSector2}/{t.FastestSector3}");
Check(Near(t.WorldBestLapTime, 208.75f), $"snelste van iedereen: {t.WorldBestLapTime}");

// Beweging: zelfde assen als AMS2, draaisnelheid omgedraaid
Check(Near(t.LocalVelocity[2], -40f) && Near(t.LocalVelocity[0], 1.5f), "lokale snelheid ongewijzigd (+z achteruit)");
Check(Near(t.Speed, MathF.Sqrt(1.5f * 1.5f + 40f * 40f)), $"snelheid m/s: {t.Speed}");
Check(Near(t.AngularVelocity[1], -0.5f), $"gierhoeksnelheid omgedraaid: {t.AngularVelocity[1]}");
Check(Near(t.LocalAcceleration[2], 12f), "versnelling ongewijzigd");
Check(Near(t.WorldPosition[0], 100f) && Near(t.WorldPosition[2], -250f), "wereldpositie");
Check(Near(t.WorldVelocity[2], -40f), "wereldsnelheid via oriëntatiematrix");

// Auto
Check(t.Gear == 4 && t.NumGears == 7, $"versnelling: {t.Gear}/{t.NumGears}");
Check(Near(t.RPM, 8000f) && Near(t.MaxRPM, 9500f), "toerental");
Check(Near(t.Throttle, 0.75f) && Near(t.Steering, -0.25f), "invoer");
Check(Near(t.FuelLevel, 0.3f) && Near(t.FuelCapacity, 100f) && Near(t.FuelLiters, 30f), $"brandstof: {t.FuelLiters} l");
Check(Near(t.BrakeBias, 0.44f), $"remverdeling: {t.BrakeBias}");
Check(Near(t.BatteryCharge, 0.62f) && t.ElectricMotorState == 3, $"hybride: accu {t.BatteryCharge}, motor {t.ElectricMotorState}");
Check(Near(t.BrakeMigration, 1.5f), $"remmigratie: {t.BrakeMigration}");
Check(t.MotorMap == 3, $"motormap: {t.MotorMap}");
Check(t.ABSActive && t.AntiLockSetting == 2 && t.TractionControlSetting == 3, "ABS/TC");

// Banden: slijtage 1 - mWear, Kelvin → Celsius, meters → cm
Check(Near(t.TyreWear[0], 0.1f) && Near(t.TyreWear[3], 0.4f), $"slijtage: {t.TyreWear[0]} .. {t.TyreWear[3]}");
// De bandentemperatuur komt uit de kern (mTireInnerLayerTemperature), niet uit het
// oppervlak: dat is het getal dat LMU zelf toont, en het oppervlak springt te hard.
Check(Near(t.TyreTempCenter[0], 110f) && Near(t.TyreTempCenter[3], 113f) && Near(t.TyreTempLeft[0], 100f),
    $"bandentemperatuur uit de kern: {t.TyreTempCenter[0]:F1} C");
Check(Near(t.TyreTemp[1], 111f), "TyreTemp = midden van de kern");
// Het oppervlak blijft als loopvlak beschikbaar, in Kelvin (AMS2-afspraak).
Check(Near(t.TyreTreadTemp[0], 358.15f, 0.2f) && Near(t.TyreLayerTemp[0], 378.15f, 0.2f),
    $"oppervlak blijft bewaard: loopvlak {t.TyreTreadTemp[0]:F1} K, kern {t.TyreLayerTemp[0]:F1} K");
Check(Near(t.TyreCarcassTemp[2], 390.15f, 0.2f), $"karkas in Kelvin: {t.TyreCarcassTemp[2]:F1}");
Check(Near(t.RideHeight[0], 5f), $"rijhoogte cm: {t.RideHeight[0]}");
// Remtemperatuur komt in Kelvin binnen (673,15 = 400 graden), ook al zegt de header Celsius.
Check(Near(t.TyrePressure[2], 182f) && Near(t.BrakeTemp[3], 403f, 0.2f), $"druk en remtemperatuur: {t.BrakeTemp[3]:F1} C");
Check((t.TyreFlags[3] & (uint)TyreFlags.Inflated) == 0 && (t.TyreFlags[0] & (uint)TyreFlags.Inflated) != 0, "lekke band RR");
Check(t.TyreCompound[0] == "Medium" && t.TyreCompound[3] == "Hard", "bandensoort voor/achter");

// Weer
Check(Near(t.AmbientTemp, 21.5f) && Near(t.TrackTemp, 30.25f) && Near(t.RainDensity, 0.2f), "weer");
Check(Near(t.WindSpeed, 5f), $"wind: {t.WindSpeed}");

// Deelnemers en tekencodering
Check(t.NumParticipants == 3 && t.Participants.Length == 3, "3 deelnemers");
Check(t.Participants[0].Name == "Sébastien Buemi", $"Windows-1252-naam: {t.Participants[0].Name}");
Check(t.Participants[2].Name == "Jürgen Müller", $"UTF-8-naam: {t.Participants[2].Name}");
Check(t.Participants[2].PitMode == PitMode.InPit, $"deelnemer in pit: {t.Participants[2].PitMode}");
Check(t.Participants[1].CurrentSector == 1, "sector deelnemer");

// Green sectors (11) make no yellow: the car gets its blue flag
Check(t.HighestFlag != FlagColour.Yellow, "groene sectorvlaggen (11) leveren geen gele vlag op");

// Nieuwe frames tellen door
var seq = t.SequenceNumber;
Thread.Sleep(100);
var t2 = reader.ReadTelemetry();
Check(t2 != null && t2.SequenceNumber > seq, $"volgnummer loopt door: {seq} → {t2?.SequenceNumber}");

// Lock: het "spel" houdt het 300 ms vast; lezen moet snel terugkomen met het vorige frame.
while (!output.Contains("identity mismatch") && !fake.HasExited) Thread.Sleep(5);
var mismatch = reader.ReadTelemetry();
Check(mismatch == null && reader.IsConnected, "tijdelijke speler-ID mismatch publiceert geen gemengd frame en behoudt verbinding");
while (!output.Contains("identity restored") && !fake.HasExited) Thread.Sleep(5);
Check(reader.ReadTelemetry()?.TrackLimits?.NumPenalties == 2, "lezer herstelt na tijdelijke speler-ID mismatch");

while (!output.Contains("holding") && !fake.HasExited) Thread.Sleep(5);
Thread.Sleep(20);
var sw = Stopwatch.StartNew();
var during = reader.ReadTelemetry();
sw.Stop();
Check(during != null, "tijdens vastgehouden lock: vorig frame i.p.v. null");
Check(sw.ElapsedMilliseconds < 150, $"begrensd wachten: {sw.ElapsedMilliseconds} ms");
Check(released.Task.Wait(2000), "spel liet lock los");

// A local yellow (1) in another sector is no flag for the player; in the player's own sector it is yellow, above blue
while (!output.Contains("yellow elsewhere") && !fake.HasExited) Thread.Sleep(5);
Thread.Sleep(40);
var elsewhere = reader.ReadTelemetry();
Check(elsewhere?.HighestFlag == FlagColour.Blue, $"geel in een andere sector: geen gele vlag ({elsewhere?.HighestFlag})");
while (!output.Contains("yellow here") && !fake.HasExited) Thread.Sleep(5);
Thread.Sleep(40);
var here = reader.ReadTelemetry();
Check(here?.HighestFlag == FlagColour.Yellow, $"geel in de eigen sector: gele vlag ({here?.HighestFlag})");

// Race uitgereden en terug naar het uitslagenscherm: de sessie moet eindigen, zodat de
// app de analyse doet in plaats van de sessie open te laten staan tot het afsluiten.
while (!output.Contains("finished") && !fake.HasExited) Thread.Sleep(10);
Thread.Sleep(60);
var afterFinish = reader.ReadTelemetry();
Check(afterFinish != null && afterFinish.GameState == GameState.FrontEnd,
    $"na de finish eindigt de sessie: {afterFinish?.GameState}");

// Na het lock: blijven lezen terwijl het spel schrijft - het spel mag nooit vastlopen.
for (int i = 0; i < 200; i++) { reader.ReadTelemetry(); Thread.Sleep(2); }
Thread.Sleep(50);
lock (output) Check(!output.Any(l => l.StartsWith("DEADLOCK")), "spel nooit geblokkeerd door de lezer");

// Spel weg: na stilstaande data loskoppelen
fake.WaitForExit(10000);
gameRunning = false;
TelemetryData? last = null;
for (int i = 0; i < 60; i++) last = reader.ReadTelemetry();
Check(last == null && !reader.IsConnected, "loskoppelen als het spel weg is");
lock (output) Check(output.Contains("done"), "fake_lmu netjes klaar");

Console.WriteLine(failures == 0 ? "ALLES GOED" : $"{failures} MISLUKT");
return failures == 0 ? 0 : 1;
