using System.Runtime.InteropServices;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.SharedMemory.Lmu;
using PitCrewSharp.Core.SharedMemory.RaceRoom;
using L = PitCrewSharp.Core.SharedMemory.Lmu.LmuLayout;
using N = PitCrewSharp.Core.SharedMemory.RaceRoom.Native.Data;

int passed = 0, failed = 0;
void Check(bool ok, string name)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (ok) passed++; else failed++;
}
void Reject(byte[] frame, string name)
{
    try { RaceRoomFrameParser.Parse(frame); Check(false, name); }
    catch (InvalidDataException) { Check(true, name); }
}

var rr = RaceRoomFrameParser.Parse(RaceRoomFrame());
Check(rr.TyreLoad == null && rr.TyreSlipAngle == null && rr.TyreAligningTorque == null && float.IsNaN(rr.SteeringShaftTorque),
    "RaceRoom without tyre load (-1/0) gives none, and never a slip angle or force feedback torque");
var gripFrame = RaceRoomFrame();
int playerAt = Offset<N.Shared>(nameof(N.Shared.Player)) + Offset<N.PlayerData>(nameof(N.PlayerData.Camber));
Set(gripFrame, playerAt, -0.04d); Set(gripFrame, playerAt + 24, -0.02d);
int loadAt = Offset<N.Shared>(nameof(N.Shared.TireLoad));
for (int w = 0; w < 4; w++) Set(gripFrame, loadAt + w * 4, 3000f + w);
var rrGrip = RaceRoomFrameParser.Parse(gripFrame);
Check(rrGrip.TyreLoad is [3000, 3001, 3002, 3003] && rrGrip.TyreCamber is { } camberRr
    && MathF.Abs(camberRr[0] - (float)(-0.04 * 180 / Math.PI)) < 1e-3f && MathF.Abs(camberRr[3] - (float)(-0.02 * 180 / Math.PI)) < 1e-3f,
    "RaceRoom grip per wheel: TireLoad in N and the player's camber in degrees"); 
Check(rr.GameState == GameState.IngameReplay && rr.Replay is { Active: true, FieldAvailable: true },
    "RaceRoom's explicit replay flag opens a replay with its full scoring field");
Check(rr.TrackName == "Spa" && rr.TrackVariation == "Grand Prix" && rr.TrackLength == 7004,
    "RaceRoom native UTF-8 names and track distance preserve identity");
Check(rr.Participants.Length == 2 && rr.Participants[1].Name == "André Jansen" && rr.Participants[1].RacePosition == 2
    && rr.Participants[1].LapsCompleted == 4 && rr.Participants[1].CurrentLapDistance == 1200 && rr.Participants[1].Speed == 45,
    "RaceRoom driver names, ranks, completed laps, distances and speeds remain coherent");
Check(rr.Participants[1].RaceState == RaceState.DNF && rr.Participants[1].PitMode != PitMode.None,
    "RaceRoom's explicit finish and pit states are preserved");
Check(rr.Replay is { VehicleTelemetryAvailable: false, InputsAvailable: false, WheelTelemetryAvailable: false,
    WeatherAvailable: false, RaceClockAvailable: false, PositionSeconds: null },
    "RaceRoom does not claim camera physics, replay cursor, weather or absolute race-clock evidence");
var bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.GamePaused), 1); Shared(bytes, nameof(N.Shared.GameInMenus), 1);
rr = RaceRoomFrameParser.Parse(bytes);
Check(rr.GameState == GameState.IngamePaused && rr.Replay?.Active == true,
    "RaceRoom paused replay stays a replay even while replay controls report menus");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.GameInReplay), 0); Shared(bytes, nameof(N.Shared.ControlType), 3);
Check(RaceRoomFrameParser.Parse(bytes).Replay?.Active == true, "RaceRoom replay control cannot be recorded as live driving");
Shared(bytes, nameof(N.Shared.GameInMenus), 1);
Check(RaceRoomFrameParser.Parse(bytes) is { GameState: GameState.FrontEnd, Replay.Active: false },
    "RaceRoom stale replay control cannot hide the real menu after replay closes");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.GameInReplay), 0); Shared(bytes, nameof(N.Shared.ControlType), 0);
rr = RaceRoomFrameParser.Parse(bytes);
Check(rr.GameState == GameState.IngamePlaying && rr.Replay is { Active: false, InputsAvailable: true },
    "RaceRoom live player driving remains live");
Shared(bytes, nameof(N.Shared.GameInMenus), 1);
Check(RaceRoomFrameParser.Parse(bytes).GameState == GameState.FrontEnd, "RaceRoom's real menu leaves replay/live driving");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.VersionMajor), 2); Reject(bytes, "RaceRoom refuses unsupported major version");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.VersionMinor), 6);
Check(RaceRoomFrameParser.Parse(bytes).TrackName == "Spa", "RaceRoom 3.6 (the game on 26 October 2026) with the 3.5 layout is read");
Shared(bytes, nameof(N.Shared.AllDriversOffset), RaceRoomFrameParser.DriversOffset + 8);
Reject(bytes, "RaceRoom refuses a later version whose layout moved");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.VersionMinor), 4); Reject(bytes, "RaceRoom refuses an older minor version");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.AllDriversOffset), RaceRoomFrameParser.DriversOffset + 4);
Reject(bytes, "RaceRoom refuses shifted driver-array metadata");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.DriverDataSize), RaceRoomFrameParser.DriverSize - 4);
Reject(bytes, "RaceRoom refuses a different driver stride");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.NumCars), 129); Reject(bytes, "RaceRoom rejects out-of-bounds field count");
Reject(new byte[RaceRoomFrameParser.Size - 1], "RaceRoom refuses a short native buffer before offset reads");
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.CarSpeed), float.NaN);
Check(RaceRoomFrameParser.Parse(bytes).Speed == 0, "RaceRoom non-finite vehicle speed cannot reach numerical analysis");
// API 3.6 (published 27 October 2026) and what 3.5 already gave that no coach used (28 October): the start procedure, the car's
// own tyre and brake windows, race control, the pit window, damage and the force feedback past full scale
bytes = RaceRoom36Frame();
var r36 = RaceRoomFrameParser.Parse(bytes);
Check(r36.Start is { Mode: PitCrewSharp.Core.Models.StartMode.Rolling, Groups: 2, Group: 1, Phase: PitCrewSharp.Core.Models.StartPhase.Corridor,
        FormationSlot: 3, KeepRight: true, Follow: "André Jansen", Offence: PitCrewSharp.Core.Models.StartOffence.JumpedStart }
    && MathF.Abs(r36.Start.FormationSpeed - 22.2f) < 1e-4f && r36.Start.CorridorLapDistance == 6500,
    "RaceRoom 3.6 start: rolling, the group and phase, the car to follow by name, the formation speed and a jumped start");
Check(r36.TyreTempWindow is [60, 85, 110] && r36.BrakeTempWindow is [250, 550, 850],
    "RaceRoom gives the car's own tyre and brake windows (cold, optimal, hot)");
Check(r36 is { TrackLimitWarnings: 2, IncidentPoints: 7, MaxIncidentPoints: 20, YellowPlacesGained: 1, YellowCausedByPlayer: false,
        YellowAtLapDistance: 3000, OpenPenalty: PitCrewSharp.Core.Models.RacePenalty.SlowDown, PitSchedule: PitSchedule.None },
    "RaceRoom race control: track-limit warnings, incident points of the maximum, a place to give back, the yellow's place, a slow-down");
Check(r36 is { PitWindow: PitCrewSharp.Core.Models.PitWindowState.Open, PitWindowStart: 5, PitWindowEnd: 12, PitWindowInMinutes: false, EnforcedPitStopLap: 12 },
    "RaceRoom pit window by laps: open from 5 to 12, and lap 12 as the mandatory stop's last lap");
Check(MathF.Abs(r36.GearboxDamage - 0.4f) < 1e-4f && MathF.Abs(r36.SuspensionDamageOverall - 0.25f) < 1e-4f && r36.AeroDamage == 0 && r36.EngineDamage == 0,
    "RaceRoom damage: 1 = whole becomes 0, the gearbox and the suspension as one number");
Check(r36.TyreCompound is ["Soft", "Soft", "Soft", "Soft"] && r36.DrsState == (DrsState.Installed | DrsState.AvailableNow)
    && MathF.Abs(r36.SteeringForceOutput - 1.3f) < 1e-4f,
    "RaceRoom tyre, DRS and the force feedback output the FFB graph shows");
Set(bytes, Offset<N.Shared>(nameof(N.Shared.Flags)) + Offset<N.Flags>(nameof(N.Flags.YellowCausedIt)), 1);
Driver(bytes, 0, nameof(N.DriverData.PenaltyType), 0);
Shared(bytes, nameof(N.Shared.SessionLengthFormat), 0);
r36 = RaceRoomFrameParser.Parse(bytes);
Check(r36 is { YellowCausedByPlayer: true, PitSchedule: PitSchedule.DriveThrough, OpenPenalty: PitCrewSharp.Core.Models.RacePenalty.None,
        PitWindowInMinutes: true, EnforcedPitStopLap: 0 },
    "RaceRoom: the player's own yellow, a drive-through as AMS2's pit schedule, a window in minutes is no mandatory lap");
Shared(bytes, nameof(N.Shared.VersionMinor), 5);
r36 = RaceRoomFrameParser.Parse(bytes);
Check(r36.Start == null && float.IsNaN(r36.SteeringForceOutput) && r36.TyreTempWindow is [60, 85, 110],
    "RaceRoom 3.5: no start procedure (its bytes were reserved) and no FFB output, the rest as before");
// The API has no car name, and without one no session was ever recorded (26 October 2026: RaceRoom found, coaches silent)
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.GameInReplay), 0);
int vehicleInfo = Offset<N.Shared>(nameof(N.Shared.VehicleInfo));
Set(bytes, vehicleInfo + Offset<N.DriverInfo>(nameof(N.DriverInfo.ModelId)), 252);
Set(bytes, vehicleInfo + Offset<N.DriverInfo>(nameof(N.DriverInfo.ClassId)), 255);
var names = new RaceRoomNames(new() { [252] = "Aquila CR1 Sports GT" }, new() { [255] = "GTR 3", [100] = "GT3" });
var named = RaceRoomFrameParser.Parse(bytes, names);
Check(named.CarName == "Aquila CR1 Sports GT" && named.CarClass == "GTR 3" && named.Participants[0].CarClass == "GT3",
    "RaceRoom names the car and the classes from the game's own data file");
Check(RaceRoomFrameParser.Parse(bytes).CarName == "RaceRoom car 252",
    "RaceRoom without the data file still names the car by its number, so a session can start");
Set(bytes, vehicleInfo + Offset<N.DriverInfo>(nameof(N.DriverInfo.ModelId)), -1);
Check(RaceRoomFrameParser.Parse(bytes, names).CarName == "", "RaceRoom without a car (the menus) has no car name");
// The spotter needs the direction of travel and the HUD the tread zones (26 October 2026: no side calls and no tyre
// temperatures in RaceRoom)
bytes = RaceRoomFrame(); Shared(bytes, nameof(N.Shared.GameInReplay), 0);
int player = Offset<N.Shared>(nameof(N.Shared.Player)), velocity = player + Offset<N.PlayerData>(nameof(N.PlayerData.Velocity));
Set(bytes, velocity, 30.0); Set(bytes, velocity + 8, 0.5); Set(bytes, velocity + 16, -40.0);
int tread = Offset<N.Shared>(nameof(N.Shared.TireTemp));   // per wheel: Left, Center, Right, then three single values (24 bytes)
Set(bytes, tread, 81f); Set(bytes, tread + 4, 84f); Set(bytes, tread + 8, 87f); Set(bytes, tread + 24, 90f);
var moving = RaceRoomFrameParser.Parse(bytes);
Check(moving.WorldVelocity is [30, 0.5f, -40] && moving.TyreTempLeft[0] == 81 && moving.TyreTempCenter[0] == 84
    && moving.TyreTempRight[0] == 87 && moving.TyreTempLeft[1] == 90 && moving.TyreTemp[0] == 84,
    "RaceRoom gives the spotter the direction of travel and the HUD left, centre and right of every tread");
var installed = RaceRoomNames.Load();
if (installed.CarCount > 0)
    Check(installed.CarCount >= 300 && installed.Car(252) == "Aquila CR1 Sports GT", "RaceRoom's r3e-data.json on this PC gives the car names");
if (OperatingSystem.IsWindows())
{
    string name = "PitCrew-RaceRoom-Test-" + Guid.NewGuid().ToString("N");
    using var map = MemoryMappedFile.CreateNew(name, RaceRoomFrameParser.Size);
    using var write = map.CreateViewAccessor();
    var ctor = typeof(RaceRoomSharedMemoryReader).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
        null, [typeof(string), typeof(Func<bool>)], null)!;
    bool running = true;
    using var reader = (RaceRoomSharedMemoryReader)ctor.Invoke([name, (Func<bool>)(() => running)]);
    bytes = RaceRoomFrame(); write.WriteArray(0, bytes, 0, bytes.Length);
    Check(reader.ReadTelemetry() is { GameState: GameState.IngameReplay, Participants.Length: 2 },
        "actual RaceRoom reader connects to a private native map and publishes replay data");
    Shared(bytes, nameof(N.Shared.VersionMajor), 2); write.WriteArray(0, bytes, 0, bytes.Length);
    Check(reader.ReadTelemetry() == null && reader.LastConnectError != null,
        "actual RaceRoom reader refuses an unsupported snapshot without reusing stale replay data");
    bytes = RaceRoomFrame(); write.WriteArray(0, bytes, 0, bytes.Length);
    Check(reader.ReadTelemetry() != null && reader.LastConnectError == null,
        "actual RaceRoom reader recovers when a valid native snapshot returns");
    running = false;
    Check(reader.ReadTelemetry() == null && !reader.IsConnected,
        "actual RaceRoom reader leaves a retained memory map when the game exits");
}

var lmu = new LmuFrameParser();
bytes = LmuFrame();
var lm = lmu.Parse(bytes);
Check(lm.GameState == GameState.IngameReplay && lm.Replay is { Active: true, FieldAvailable: true },
    "LMU standalone replay is detected outside realtime even after the player's finish");
Check(lm.Replay is { VehicleTelemetryAvailable: false, InputsAvailable: false, WheelTelemetryAvailable: false,
    PositionSeconds: null, RaceClockAvailable: false }, "LMU does not confuse player telemetry or scoring ET with replay focus/cursor");
bytes = LmuFrame();
Set(bytes, L.Root.Telemetry + L.TelemetryBlock.TelemInfo + L.Telem.ID, 11);
lm = lmu.Parse(bytes);
Check(lm is { GameState: GameState.IngameReplay, Position: 1, Participants.Length: 2, TrackLimits.Wheels.Length: 0 }
    && lm.Replay is { Active: true, VehicleTelemetryAvailable: false },
    "LMU explicit replay keeps coherent scoring but discards mismatching camera telemetry");
bytes[Vehicle(0) + L.Vehicle.Control] = 1;
try { lmu.Parse(bytes); Check(false, "LMU live scoring mismatch still rejects even if another car has replay control"); }
catch (InvalidDataException) { Check(true, "LMU live scoring mismatch still rejects even if another car has replay control"); }
bytes = LmuFrame(); Set(bytes, L.Root.Scoring + L.ScoringBlock.ScoringInfo + L.ScoringInfo.NumVehicles, 0);
Check(lmu.Parse(bytes).GameState == GameState.FrontEnd,
    "LMU leaving to the menu still ends live handling when stale player telemetry remains allocated");
bytes = LmuFrame();
int si = L.Root.Scoring + L.ScoringBlock.ScoringInfo;
bytes[si + L.ScoringInfo.GamePhase] = 9;
Check(lmu.Parse(bytes) is { GameState: GameState.IngamePaused, Replay.Active: true }, "LMU replay pause keeps explicit replay identity");
bytes = LmuFrame(); bytes[L.Root.Telemetry + L.TelemetryBlock.PlayerHasVehicle] = 0;
bytes[Vehicle(0) + L.Vehicle.IsPlayer] = 0;
Check(lmu.Parse(bytes).Replay?.Active == true, "LMU all-replay scoring field works without a player telemetry slot");
bytes[Vehicle(1) + L.Vehicle.Control] = 2;
Check(lmu.Parse(bytes).Replay?.Active == false, "LMU absent player telemetry alone is not a replay flag");
bytes = LmuFrame(); bytes[si + L.ScoringInfo.InRealtime] = 1;
bytes[Vehicle(0) + L.Vehicle.Control] = 1; bytes[Vehicle(0) + L.Vehicle.FinishStatus] = 0;
lm = lmu.Parse(bytes);
Check(lm.GameState == GameState.IngamePlaying && lm.Replay is { Active: false, VehicleTelemetryAvailable: true },
    "LMU live matching player data remains available without changing live state");
int wheel0 = L.Root.Telemetry + L.TelemetryBlock.TelemInfo + L.Telem.Wheel;
Set(bytes, wheel0 + L.Wheel.LateralGroundVel, 2d); Set(bytes, wheel0 + L.Wheel.LongitudinalGroundVel, -40d);
Set(bytes, wheel0 + L.Wheel.TireLoad, 4200d); Set(bytes, wheel0 + L.Wheel.Camber, -0.05d);
Set(bytes, L.Root.Telemetry + L.TelemetryBlock.TelemInfo + L.Telem.SteeringShaftTorque, -12.5d);
lm = lmu.Parse(bytes);
Check(lm.SteeringShaftTorque == -12.5f && lm.TyreAligningTorque == null, "LMU steering shaft torque (what its force feedback is made of); no aligning torque per wheel");
BitConverter.GetBytes(0.75f).CopyTo(bytes, L.Root.Generic + L.Generic.FFBTorque);
lm = lmu.Parse(bytes);
Check(lm.SteeringForceRaw == 0.75f && float.IsNaN(lm.SteeringForceOutput),
    "LMU FFBTorque in the generic block is the raw force feedback signal; no clipping advice until its scale is proven");
Check(lm.TyreSlipAngle is { Length: 4 } slipLmu && MathF.Abs(slipLmu[0] - (float)(Math.Atan2(2, 40) * 180 / Math.PI)) < 1e-3f && slipLmu[1] == 0
    && lm.TyreLoad?[0] == 4200 && lm.TyreCamber is { } camberLmu && MathF.Abs(camberLmu[0] - (float)(-0.05 * 180 / Math.PI)) < 1e-3f,
    "LMU grip per wheel: slip angle from the contact patch over the ground (forward negative), load in N, camber in degrees");
Console.WriteLine($"{passed} passed, {failed} failed; RaceRoom native size={RaceRoomFrameParser.Size}, driver stride={RaceRoomFrameParser.DriverSize}.");
return failed == 0 ? 0 : 1;

static byte[] RaceRoomFrame()
{
    var b = new byte[RaceRoomFrameParser.Size];
    Shared(b, nameof(N.Shared.VersionMajor), 3); Shared(b, nameof(N.Shared.VersionMinor), 5);
    Shared(b, nameof(N.Shared.AllDriversOffset), RaceRoomFrameParser.DriversOffset);
    Shared(b, nameof(N.Shared.DriverDataSize), RaceRoomFrameParser.DriverSize);
    Shared(b, nameof(N.Shared.GameInReplay), 1); Shared(b, nameof(N.Shared.NumCars), 2);
    Shared(b, nameof(N.Shared.SessionType), 2); Shared(b, nameof(N.Shared.SessionPhase), 5);
    SharedText(b, nameof(N.Shared.TrackName), "Spa"); SharedText(b, nameof(N.Shared.LayoutName), "Grand Prix");
    Shared(b, nameof(N.Shared.LayoutLength), 7004f); Shared(b, nameof(N.Shared.ControlType), 0);
    for (int i = 0; i < 2; i++)
    {
        int d = RaceRoomFrameParser.DriversOffset + 4 + i * RaceRoomFrameParser.DriverSize;
        int info = d + Offset<N.DriverData>(nameof(N.DriverData.DriverInfo));
        SetText(b, info + Offset<N.DriverInfo>(nameof(N.DriverInfo.Name)), i == 0 ? "Jan de Vries" : "André Jansen");
        Set(b, info + Offset<N.DriverInfo>(nameof(N.DriverInfo.ClassId)), i == 0 ? 100 : 200);
        Set(b, info + Offset<N.DriverInfo>(nameof(N.DriverInfo.SlotId)), i);
        Set(b, d + Offset<N.DriverData>(nameof(N.DriverData.Place)), i + 1);
        Set(b, d + Offset<N.DriverData>(nameof(N.DriverData.CompletedLaps)), 4);
        Set(b, d + Offset<N.DriverData>(nameof(N.DriverData.LapDistance)), 1500f - i * 300);
        Set(b, d + Offset<N.DriverData>(nameof(N.DriverData.CarSpeed)), 45f);
        Set(b, d + Offset<N.DriverData>(nameof(N.DriverData.FinishStatus)), i == 0 ? 0 : 2);
        Set(b, d + Offset<N.DriverData>(nameof(N.DriverData.InPitlane)), i);
    }
    return b;
}
static byte[] RaceRoom36Frame()
{
    var b = RaceRoomFrame();
    Shared(b, nameof(N.Shared.VersionMinor), 6); Shared(b, nameof(N.Shared.GameInReplay), 0);
    Shared(b, nameof(N.Shared.StartMode), 1); Shared(b, nameof(N.Shared.StartGroupCount), 2);
    Shared(b, nameof(N.Shared.FormationSpeedLimit), 22.2f); Shared(b, nameof(N.Shared.FormationPaceFloor), -1f);
    Shared(b, nameof(N.Shared.StartCorridorLapDistance), 6500f); Shared(b, nameof(N.Shared.FormationSide), 1);
    Shared(b, nameof(N.Shared.FormationFollowSlotId), 1); Shared(b, nameof(N.Shared.PitlaneStartDelayRemaining), -1f);
    Shared(b, nameof(N.Shared.StartPenaltyPending), 1);
    Driver(b, 0, nameof(N.DriverData.StartGroup), 1); Driver(b, 0, nameof(N.DriverData.StartPhase), 1);
    Driver(b, 0, nameof(N.DriverData.FormationSlot), 3); Driver(b, 0, nameof(N.DriverData.PenaltyType), 4);
    Driver(b, 1, nameof(N.DriverData.PenaltyType), -1);
    // The front left's window: TireData's first wheel, so the offset of the field in its struct
    int tyre = Offset<N.Shared>(nameof(N.Shared.TireTemp)), brake = Offset<N.Shared>(nameof(N.Shared.BrakeTemp));
    Set(b, tyre + Offset<N.TireTempInformation>(nameof(N.TireTempInformation.ColdTemp)), 60f);
    Set(b, tyre + Offset<N.TireTempInformation>(nameof(N.TireTempInformation.OptimalTemp)), 85f);
    Set(b, tyre + Offset<N.TireTempInformation>(nameof(N.TireTempInformation.HotTemp)), 110f);
    Set(b, brake + Offset<N.BrakeTemp>(nameof(N.BrakeTemp.ColdTemp)), 250f);
    Set(b, brake + Offset<N.BrakeTemp>(nameof(N.BrakeTemp.OptimalTemp)), 550f);
    Set(b, brake + Offset<N.BrakeTemp>(nameof(N.BrakeTemp.HotTemp)), 850f);
    Shared(b, nameof(N.Shared.CutTrackWarnings), 2); Shared(b, nameof(N.Shared.IncidentPoints), 7);
    Shared(b, nameof(N.Shared.MaxIncidentPoints), 20);
    int flags = Offset<N.Shared>(nameof(N.Shared.Flags));
    Set(b, flags + Offset<N.Flags>(nameof(N.Flags.YellowPositionsGained)), 1);
    Set(b, flags + Offset<N.Flags>(nameof(N.Flags.ClosestYellowDistanceIntoTrack)), 3000f);
    Shared(b, nameof(N.Shared.PitWindowStatus), 2); Shared(b, nameof(N.Shared.PitWindowStart), 5);
    Shared(b, nameof(N.Shared.PitWindowEnd), 12); Shared(b, nameof(N.Shared.SessionLengthFormat), 1);
    int damage = Offset<N.Shared>(nameof(N.Shared.CarDamage));
    Set(b, damage + Offset<N.CarDamage>(nameof(N.CarDamage.Engine)), 1f);
    Set(b, damage + Offset<N.CarDamage>(nameof(N.CarDamage.Transmission)), 0.6f);
    Set(b, damage + Offset<N.CarDamage>(nameof(N.CarDamage.Aerodynamics)), -1f);
    Set(b, damage + Offset<N.CarDamage>(nameof(N.CarDamage.Suspension)), 0.75f);
    Shared(b, nameof(N.Shared.TireTypeFront), 0); Shared(b, nameof(N.Shared.TireSubtypeFront), 2);
    Shared(b, nameof(N.Shared.TireTypeRear), 0); Shared(b, nameof(N.Shared.TireSubtypeRear), 2);
    int drs = Offset<N.Shared>(nameof(N.Shared.Drs));
    Set(b, drs + Offset<N.DRS>(nameof(N.DRS.Equipped)), 1); Set(b, drs + Offset<N.DRS>(nameof(N.DRS.Available)), 1);
    Set(b, Offset<N.Shared>(nameof(N.Shared.Player)) + Offset<N.PlayerData>(nameof(N.PlayerData.SteeringForcePercentage)), 1.3d);
    return b;
}
static void Driver<T>(byte[] b, int i, string field, T value) where T : struct =>
    Set(b, RaceRoomFrameParser.DriversOffset + 4 + i * RaceRoomFrameParser.DriverSize + Offset<N.DriverData>(field), value);
static void Shared<T>(byte[] b, string field, T value) where T : struct => Set(b, Offset<N.Shared>(field), value);
static void SharedText(byte[] b, string field, string value) => SetText(b, Offset<N.Shared>(field), value);
static int Offset<T>(string field) where T : struct => (int)Marshal.OffsetOf<T>(field);
static void Set<T>(byte[] b, int offset, T value) where T : struct => MemoryMarshal.Write(b.AsSpan(offset), in value);
static void SetText(byte[] b, int offset, string value) => Encoding.UTF8.GetBytes(value).CopyTo(b, offset);
static int Vehicle(int index) => L.Root.Scoring + L.ScoringBlock.VehicleScoring + index * L.Vehicle.Size;
static byte[] LmuFrame()
{
    var b = new byte[L.MapSize]; int si = L.Root.Scoring + L.ScoringBlock.ScoringInfo, tb = L.Root.Telemetry;
    SetText(b, si + L.ScoringInfo.TrackName, "Spa"); Set(b, si + L.ScoringInfo.NumVehicles, 2);
    Set(b, si + L.ScoringInfo.LapDist, 7004d); Set(b, si + L.ScoringInfo.Session, 10);
    b[si + L.ScoringInfo.GamePhase] = 8; // completed race, outside realtime driving
    b[tb + L.TelemetryBlock.PlayerHasVehicle] = 1; b[tb + L.TelemetryBlock.ActiveVehicles] = 1;
    int t = tb + L.TelemetryBlock.TelemInfo;
    Set(b, t + L.Telem.ID, 10); Set(b, t + L.Telem.ElapsedTime, 100d);
    for (int i = 0; i < 2; i++)
    {
        int v = Vehicle(i); Set(b, v + L.Vehicle.ID, 10 + i);
        b[v + L.Vehicle.Control] = 3; b[v + L.Vehicle.Place] = (byte)(i + 1);
        b[v + L.Vehicle.FinishStatus] = 1;
        SetText(b, v + L.Vehicle.DriverName, "Driver " + i); SetText(b, v + L.Vehicle.VehicleClass, "GT3");
    }
    b[Vehicle(0) + L.Vehicle.IsPlayer] = 1;
    return b;
}
