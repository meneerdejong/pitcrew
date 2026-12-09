using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

int passed = 0, failed = 0;
void Check(bool ok, string what)
{ Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (ok) passed++; else failed++; }
void Int(byte[] bytes, int offset, int value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
void Float(byte[] bytes, int offset, float value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
void Long(byte[] bytes, int offset, ulong value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
void Wide(byte[] bytes, int offset, string value) => Encoding.Unicode.GetBytes(value).CopyTo(bytes, offset);
void Utf(byte[] bytes, int offset, string value) => Encoding.UTF8.GetBytes(value).CopyTo(bytes, offset);

// Original AC's graphics coordinates begin at 252. ACC has activeCars there and its own coordinates from 256 (v1.8.12).
using (var reader = new ACSharedMemoryReader())
using (var physics = MemoryMappedFile.CreateNew(null, 800))
using (var graphics = MemoryMappedFile.CreateNew(null, 304))
using (var p = physics.CreateViewAccessor())
using (var g = graphics.CreateViewAccessor())
{
    const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
    void Set(string name, object value) => typeof(ACSharedMemoryReader).GetField(name, flags)!.SetValue(reader, value);
    Set("_accPhysics", p); Set("_accGraphics", g); Set("_cachedTrackName", "Monza");
    Set("_cachedTrackLength", 5793f);
    TelemetryData Read() => (TelemetryData)typeof(ACSharedMemoryReader).GetMethod("ReadAllData", flags)!.Invoke(reader, null)!;
    p.Write(0, 13); p.Write(28, 250f);
    g.Write(0, 77); g.Write(4, 1); g.Write(244, 0.5f); g.Write(252, 10f); g.Write(256, 20f); g.Write(260, 30f);
    var replay = Read();
    Check(replay.GameState == GameState.IngameReplay && replay.Replay?.Active == true && replay.SequenceNumber == 77,
        "AC replay uses the graphics status and packet, not frozen player physics");
    Check(replay.Replay is { PlaybackSpeed: 0.5f, FocusWorldPosition: [10, 20, 30] }, "AC exports native replay speed and picture position");
    Check(replay.Replay is { VehicleTelemetryAvailable: false, InputsAvailable: false, WheelTelemetryAvailable: false }
        && replay.Participants.Length == 0, "AC does not claim replay-camera physics or a named race field");
    g.Write(244, float.NaN); Check(Read().Replay?.PlaybackSpeed == null, "invalid AC replay multiplier remains unknown");
    g.Write(4, 3); Check(Read().Replay?.Active == null, "AC pause does not guess whether the paused session was replay");
    g.Write(4, 2); Check(Read().Replay?.Active == false && Read().SequenceNumber == 13, "AC live status clears replay and retains its physics sequence");
}

{
    byte[] p = new byte[800], g = new byte[4900], s = new byte[208];
    Int(g, 4, 1); Utf(s, 136, "Spa"); Utf(s, 36, "Race"); Int(s, 88, 1); Int(g, 2544, 10); Float(s, 204, 7000);
    Long(g, 8, 222); Long(g, 24, 111); Long(g, 3940, 111); Long(g, 3956, 222);
    Float(g, 3124, 11); Float(g, 3136, 22);
    var t = AcEvoSharedMemoryReader.Map(p, g, s, new());
    Check(t?.Replay is { Active: true, FocusWorldPosition: [22, 0, 0] } && t.WorldPosition[0] == 11,
        "EVO replay joins picture position to the focused GUID rather than the player's row");
    Check(t?.Replay?.FocusId.EndsWith("00000000000000DE0000000000000000") == true && t.ViewingOtherCar,
        "EVO keeps the native focus identity separate from the player");
    Check(t?.Replay is { VehicleTelemetryAvailable: false, InputsAvailable: false } && t.Participants.Length == 0,
        "EVO does not invent opponent names or qualify unproven replay physics");
    Long(g, 8, 333); t = AcEvoSharedMemoryReader.Map(p, g, s, new());
    Check(t?.Replay?.FocusWorldPosition == null, "an unknown EVO focus GUID does not fall back to another car");
}

{
    byte[] p = new byte[800], g = new byte[1588], s = new byte[820];
    Int(g, 4, 1); Int(g, 8, 2); Wide(s, 134, "Spa"); Wide(s, 68, "ferrari_296_gt3");
    Wide(s, 200, "Andre"); Wide(s, 266, "de Jong"); Int(g, 252, 2);
    Int(g, 976, 7); Int(g, 980, 9); Int(g, 1216, 9); Float(g, 256, 10); Float(g, 268, 40);
    Float(s, 520, 7000); Int(g, 172, 99); Float(g, 244, 1); Int(s, 412, 8000);
    var t = AcCompetizioneSharedMemoryReader.Map(p, g, s);
    Check(t?.GameState == GameState.IngameReplay && t.Replay?.Active == true, "ACC has its own native replay status");
    Check(t?.WorldPosition[0] == 40 && t.OtherCars is [{ Id: "ACC:7", X: 10 }],
        "ACC reads activeCars/carCoordinates/carID/playerCarID at the v1.8.12 offsets (252/256/976/1216)");
    Check(t?.TrackLength == 7004 && t.LapsInEvent == 0 && t.Replay?.PlaybackSpeed == null,
        "ACC takes the track's length from its own table; the unused spline length, replay multiplier and duplicate lap count stay unused");

    // Live, as the first ACC race (26 October 2026) should have been read
    Int(g, 4, 2); Float(g, 248, 0.25f); Int(g, 164, 1); Int(g, 168, 75545); Int(s, 400, 3);
    Float(s, 416, 120); Float(s, 420, 0.1f); Float(p, 12, 30);
    Int(g, 160, 0); Int(g, 1236, 1); Int(g, 1244, 1); Int(g, 1224, 1); Int(g, 1228, 3);
    Int(g, 1408, 0); Int(g, 1580, 1500); Int(g, 1584, 2500); Int(g, 1560, 2); Float(p, 712, 88);
    t = AcCompetizioneSharedMemoryReader.Map(p, g, s);
    Check(t is { GameState: GameState.IngamePlaying, LapDistance: 1751, CurrentSector: 1, NumSectors: 3 },
        "ACC lap distance is the spline position times the length; the sector is its index, not the last sector time (75545)");
    Check(t?.FuelCapacity == 120 && MathF.Abs(t.FuelLevel - 0.25f) < 1e-6f,
        "ACC tank capacity is maxFuel at 416, not the suspension travel after it");
    Check(t?.PitMode == PitMode.DrivingIntoPits && t.HighestFlag == FlagColour.Blue,
        "ACC pit lane and flag come from isInPitLane and flag, not mandatoryPitDone and the penalty");
    // The game's own gaps (1580, 1584) are not passed on since 11 November 2026: in a recorded race "gap ahead" stood at 0.634 s
    // from lap 3 to the flag and "gap behind" never left zero. The HUD measures the gaps from the field instead.
    Check(t is { LapInvalidated: true, LapValidityKnown: null, SplitTimeAhead: 0f, SplitTimeBehind: 0f, WaterTemp: 88 }
        && MathF.Abs(t.RainDensity - 0.4f) < 1e-6f,
        "ACC lap validity while the lap runs (no claim of a verdict on the lap before: every race lap was stored invalid), no gaps of the game's own, water, rain");
    Check(t?.TyresOut == 0, "ACC: no tyre off the track reads as 0, a known value");
    Int(p, 244, 3);
    t = AcCompetizioneSharedMemoryReader.Map(p, g, s);
    Check(t?.TyresOut == 3, "ACC reads numberOfTyresOut at 244, after carDamage[5] as in AC (the server's off-track measure)");
    Int(p, 244, 77);
    t = AcCompetizioneSharedMemoryReader.Map(p, g, s);
    Check(t?.TyresOut == -1, "ACC: a number of tyres out beyond 0..4 is unknown");
    Int(p, 244, 0);
    Float(p, 152, 81); Float(p, 156, 82);
    t = AcCompetizioneSharedMemoryReader.Map(p, g, s);
    Check(t is { WorldMirrored: true } && t.TyreTempLeft[0] == 81 && t.TyreTempCenter[0] == 81 && t.TyreTempRight[1] == 82,
        "ACC's world is mirrored (the spotter's sides), and its one tyre temperature fills the HUD's three zones");
    for (int w = 0; w < 4; w++) { Float(p, 368 + w * 4, 70 + w); Float(p, 384 + w * 4, 75 + w); Float(p, 400 + w * 4, 80 + w); }
    t = AcCompetizioneSharedMemoryReader.Map(p, g, s);
    Check(t is not null && t.TyreTempLeft[0] == 80 && t.TyreTempRight[0] == 70 && t.TyreTempCenter[0] == 75
        && t.TyreTempLeft[1] == 71 && t.TyreTempRight[1] == 81,
        "ACC tread temperatures, when the game fills them, are the zones (outer on the left of a left wheel, inner on a right one)");
    for (int w = 0; w < 4; w++) { Float(p, 368 + w * 4, 0); Float(p, 384 + w * 4, 0); Float(p, 400 + w * 4, 0); }
    for (int w = 0; w < 4; w++) { Float(p, 656 + w * 4, 3.5f + w); Float(p, 72 + w * 4, 4000 + w); Float(p, 168 + w * 4, -0.05f); Float(p, 592 + w * 4, 20 + w); }
    t = AcCompetizioneSharedMemoryReader.Map(p, g, s);
    Check(t is { TyreSlipAngle: [3.5f, 4.5f, 5.5f, 6.5f], TyreLoad: [4000, 4001, 4002, 4003] }
        && MathF.Abs(t.TyreCamber![0] - (-0.05f * 180f / MathF.PI)) < 1e-4f,
        "ACC grip per wheel: slipAngle at 656, wheelLoad at 72, camberRAD at 168 in degrees");
    Check(t?.TyreAligningTorque is [20, 21, 22, 23], "ACC aligning torque per wheel (mz) at 592");
    Float(p, 308, 1.25f);
    t = AcCompetizioneSharedMemoryReader.Map(p, g, s);
    Check(t?.SteeringForceRaw == 1.25f && float.IsNaN(t.SteeringForceOutput),
        "ACC finalFF at 308 is the raw force feedback signal; no clipping advice until its scale is proven");
    Float(p, 308, 0);

    // The log line per lap: a signal that sits flat at its peak for a while is a ceiling
    var signal = new PitCrewSharp.Core.Coaching.FfbSignalLog();
    PitCrewSharp.Core.Coaching.FfbSignalLog.Lap? line = null;
    for (int i = 0; i <= 600; i++)   // 30 s at 20 Hz: 6 s of it at 0.9, the rest at 0.4
    {
        var f = new TelemetryData { LapsCompleted = i < 600 ? 0 : 1, Speed = 40, SteeringForceRaw = i % 100 < 20 ? -0.9f : 0.4f };
        line = signal.Update(f, i * 0.05) ?? line;
    }
    Check(line is { Number: 1, Peak: 0.9f, PastOneSeconds: 0 } l && Math.Abs(l.AtPeakSeconds - 6) < 0.11 && Math.Abs(l.DrivingSeconds - 30) < 0.11,
        "FFB signal log: the lap's peak (either sign), the seconds at it and past 1, of the driving time");
    for (int w = 0; w < 4; w++) { Float(p, 656 + w * 4, 0); Float(p, 72 + w * 4, 0); Float(p, 168 + w * 4, 0); Float(p, 592 + w * 4, 0); }
    var placed = new TelemetryData
    {
        PlayerName = "Andre de Jong", WorldPosition = new[] { 1f, 12f, 3f },
        OtherCars = new[] { new CarPosition("ACC:7", 10, 11, 12) },
        Participants = new[]
        {
            new ParticipantData { VehicleId = "ACC:7", Name = "Ada One", WorldPosition = new[] { 9f, 0f, 9f } },
            new ParticipantData { VehicleId = "ACC:8", Name = "Bram Two", WorldPosition = new[] { 5f, 0f, 6f } },
            new ParticipantData { VehicleId = "ACC:9", Name = "Andre de Jong", WorldPosition = new[] { 0f, 0f, 0f } },
        },
    };
    AcCompetizioneSharedMemoryReader.PlaceField(placed);
    Check(placed.Participants[0].WorldPosition is [10, 11, 12] && placed.Participants[1].WorldPosition is [5, 12, 6]
        && placed.Participants[2].WorldPosition is [1, 12, 3],
        "ACC field cars take shared memory's every-frame 3D place by id; Broadcasting's flat place gets the player's height");
    Int(g, 1236, 0); Int(g, 1244, 1);
    Check(AcCompetizioneSharedMemoryReader.Map(p, g, s)?.PitMode == PitMode.None,
        "ACC mandatory pit done is not a car in the pit lane (the whole first race was 'driving into the pits')");
    Check(AcCompetizioneSharedMemoryReader.TrackLengthFor("zandvoort") == 4259
        && AcCompetizioneSharedMemoryReader.TrackLengthFor("Zandvoort_2020") == 4259
        && AcCompetizioneSharedMemoryReader.TrackLengthFor("Brands Hatch") == 3908
        && AcCompetizioneSharedMemoryReader.TrackLengthFor("someday_track") == 0, "ACC track lengths by name, season suffix ignored");
    byte[] other = (byte[])s.Clone(); Array.Clear(other, 134, 66); Wide(other, 134, "someday_track");
    Check(AcCompetizioneSharedMemoryReader.Map(p, g, other, fallbackLength: 5000)?.LapDistance == 1250,
        "a track the table does not know uses Broadcasting's length");
    Check(t?.Replay is { FocusId.Length: 0, VehicleTelemetryAvailable: false, FieldAvailable: false }
        && t.Participants.Length == 0, "ACC shared memory does not claim camera identity or named opponents");
    Check(AcCompetizioneSharedMemoryReader.Map(p, new byte[304], s) == null, "original AC graphics cannot be parsed as ACC");
}

byte[] Packet(byte type, Action<BinaryWriter> write)
{
    using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
    writer.Write(type); write(writer); return stream.ToArray();
}
void Text(BinaryWriter writer, string value)
{ var bytes = Encoding.UTF8.GetBytes(value); writer.Write((ushort)bytes.Length); writer.Write(bytes); }
void Lap(BinaryWriter writer)
{
    writer.Write(100000); writer.Write((ushort)1); writer.Write((ushort)0); writer.Write((byte)3);
    writer.Write(30000); writer.Write(40000); writer.Write(30000);
    writer.Write((byte)0); writer.Write((byte)1); writer.Write((byte)0); writer.Write((byte)0);
}
byte[] Registration() => Packet(1, w => { w.Write(17); w.Write((byte)1); w.Write((byte)0); Text(w, ""); });
byte[] EntryList() => Packet(4, w => { w.Write(17); w.Write((ushort)2); w.Write((ushort)1); w.Write((ushort)2); });
byte[] Entry(int id, string first, string last, string? secondFirst = null, string? secondLast = null) => Packet(6, w =>
{
    w.Write((ushort)id); w.Write((byte)30); Text(w, "Team"); w.Write(id * 10); w.Write((byte)0); w.Write((byte)0);
    w.Write((ushort)12); w.Write((byte)(secondFirst != null ? 2 : 1));
    void Driver(string f, string l)
    { Text(w, f); Text(w, l); Text(w, f[..1] + l[..1]); w.Write((byte)2); w.Write((ushort)12); }
    Driver(first, last);
    if (secondFirst != null) Driver(secondFirst, secondLast!);
});
byte[] Track() => Packet(5, w => { w.Write(17); Text(w, "Spa"); w.Write(1); w.Write(7000); w.Write((byte)0); w.Write((byte)0); });
byte[] Update(float ms, bool replay = true, byte phase = 5) => Packet(2, w =>
{
    w.Write((ushort)1); w.Write((ushort)2); w.Write((byte)10); w.Write(phase);
    w.Write(9999999f); w.Write(9999999f); w.Write(2); Text(w, "set"); Text(w, "camera"); Text(w, "hud");
    w.Write((byte)(replay ? 1 : 0)); if (replay) { w.Write(ms); w.Write(200000f); }
    w.Write(43200000f); w.Write((byte)20); w.Write((byte)30); w.Write((byte)0); w.Write((byte)1); w.Write((byte)0); Lap(w);
});
byte[] Car(int id, int rank, float spline, int driver = 0, int driverCount = 1) => Packet(3, w =>
{
    w.Write((ushort)id); w.Write((ushort)driver); w.Write((byte)driverCount); w.Write((byte)4);
    w.Write(id * 100f); w.Write(id * 200f); w.Write(0f); w.Write((byte)1); w.Write((ushort)198);
    w.Write((ushort)rank); w.Write((ushort)rank); w.Write((ushort)rank); w.Write(spline); w.Write((ushort)5); w.Write(0);
    Lap(w); Lap(w); Lap(w);
});
var now = DateTime.UtcNow;
using (var broadcast = new AccBroadcastClient())
{
    Check(broadcast.ProcessPacket(Registration(), now) && broadcast.ProcessPacket(EntryList(), now)
        && broadcast.ProcessPacket(Entry(1, "Ada", "One"), now) && broadcast.ProcessPacket(Entry(2, "Bram", "Two"), now)
        && broadcast.ProcessPacket(Track(), now) && broadcast.ProcessPacket(Update(120000), now)
        && broadcast.ProcessPacket(Car(1, 1, 0.3f), now) && broadcast.ProcessPacket(Car(2, 2, 0.29f), now),
        "ACC protocol 4 accepts registration, identity, track, replay and per-car SDK fixtures");
    var frame = new TelemetryData(); broadcast.Apply(frame, now);
    Check(frame.Replay is { Active: true, PositionSeconds: 120, FocusId: "ACC:2", TimelineId: "ACC:1:2:Spa", FieldAvailable: true }
        && frame.TrackLength == 7000 && frame.Participants.Length == 2, "ACC replay time and field come from Broadcasting, not the unrelated session clock");
    Check(frame.Participants.Any(p => p.Name == "Ada One" && p.RacePosition == 1 && p.CurrentLapDistance == 2100)
        && frame.Participants.Any(p => p.Name == "Bram Two" && p.RacePosition == 2), "ACC field carries confirmed driver names, positions and lap progress");
    Check(frame.Replay?.VehicleTelemetryAvailable == false && frame.Replay?.InputsAvailable == false,
        "ACC broadcasting does not qualify absent camera physics");
    Check(!broadcast.ProcessPacket(Update(130000)[..20], now), "truncated ACC update is rejected without mutating replay context");
    var unchanged = new TelemetryData(); broadcast.Apply(unchanged, now);
    Check(unchanged.Replay?.PositionSeconds == 120, "malformed ACC datagram preserves the last complete replay position");
    Check(!broadcast.ProcessPacket(Car(2, 2, 0.2f, driver: 3), now), "unknown ACC driver indices cannot invent driver identity");
    broadcast.ProcessPacket(Entry(2, "Bram", "Two", "Cleo", "Three"), now);
    broadcast.ProcessPacket(Car(2, 2, 0.29f, driver: 0, driverCount: 2), now);
    var beforeSwap = new TelemetryData(); broadcast.Apply(beforeSwap, now);
    broadcast.ProcessPacket(Car(2, 2, 0.29f, driver: 1, driverCount: 2), now.AddMilliseconds(10));
    var afterSwap = new TelemetryData(); broadcast.Apply(afterSwap, now.AddMilliseconds(10));
    Check(beforeSwap.Participants.Single(p => p.VehicleId == "ACC:2").Name == "Bram Two"
        && afterSwap.Participants.Single(p => p.VehicleId == "ACC:2").Name == "Cleo Three"
        && beforeSwap.Replay?.TimelineId == afterSwap.Replay?.TimelineId,
        "ACC driver swaps change the observed driver name while preserving native vehicle and replay identity");
    broadcast.ProcessPacket(Update(60000), now.AddMilliseconds(250));
    var seek = new TelemetryData(); broadcast.Apply(seek, now.AddMilliseconds(250));
    Check(seek.Replay?.PositionSeconds == 60 && seek.Participants.Length == 0 && seek.Replay.FieldAvailable == false,
        "ACC seek clears the previous field before accepting new car updates");
    Check(!broadcast.Apply(new(), now.AddSeconds(3)), "stale ACC broadcast packets cannot keep a replay alive");
    broadcast.ProcessPacket(Update(60000, false), now.AddSeconds(4));
    Check(!broadcast.Apply(new(), now.AddSeconds(4)), "live broadcasting cannot be passed off as replay");
}

// Live: the field comes from Broadcasting while the player's own car stays live
using (var live = new AccBroadcastClient())
{
    live.ProcessPacket(Registration(), now); live.ProcessPacket(EntryList(), now);
    live.ProcessPacket(Entry(1, "Ada", "One"), now); live.ProcessPacket(Entry(2, "Andre", "de Jong"), now);
    live.ProcessPacket(Track(), now); live.ProcessPacket(Update(0, false, phase: 3), now);
    live.ProcessPacket(Car(1, 1, 0.3f), now); live.ProcessPacket(Car(2, 2, 0.29f), now);
    TelemetryData Driving() => new() { GameState = GameState.IngamePlaying, SessionState = SessionState.Race,
        RaceState = RaceState.Racing, PlayerName = "Andre de Jong", Position = 2, TrackLength = 7004 };
    var formation = Driving();
    Check(!live.Apply(formation, now) && live.ApplyLive(formation, now)
        && formation is { SessionState: SessionState.FormationLap, RaceState: RaceState.NotStarted, ViewingOtherCar: false, Replay: null },
        "ACC live: the formation lap and the start still to come, without turning the player's car into a replay");
    live.ProcessPacket(Update(0, false, phase: 5), now);
    var racing = Driving(); live.ApplyLive(racing, now);
    Check(racing is { SessionState: SessionState.Race, RaceState: RaceState.Racing, CarClass: "GT3" }
        && racing.Participants.Length == 2 && racing.Participants.Any(p => p.Name == "Ada One" && p.RacePosition == 1 && p.CurrentLapDistance == 0.3f * 7004),
        "ACC live: the named field with places and lap distance (in the same metres as the player), and the player's class from their own entry");
    var stale = Driving();
    Check(!live.ApplyLive(stale, now.AddSeconds(3)) && stale.Participants.Length == 0, "ACC live: a stale field is not shown");
    Check(AccBroadcastClient.ClassOf(55) == "GT4" && AccBroadcastClient.ClassOf(30) == "GT3", "ACC car models give their class");
}

// Real loopback registration: only the configured connection password is sent, never the control password or commands.
// The configuration as ACC writes it: UTF-16 little-endian without a byte-order mark.
string temp = Path.Combine(Path.GetTempPath(), "pitcrew-acc-broadcast-" + Guid.NewGuid().ToString("N") + ".json");
try
{
    using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); server.Client.ReceiveTimeout = 1500;
    int port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
    string config = JsonSerializer.Serialize(new { updListenerPort = port, connectionPassword = "synthetic-read-only-test", commandPassword = "unused-control-test" });
    byte[] written = Encoding.Unicode.GetBytes(config);
    File.WriteAllBytes(temp, written);
    using var client = new AccBroadcastClient(temp);
    client.Poll(now);
    IPEndPoint remote = new(IPAddress.Any, 0); byte[] registration = server.Receive(ref remote);
    using var stream = new MemoryStream(registration); using var read = new BinaryReader(stream, Encoding.UTF8);
    string ReadText() => Encoding.UTF8.GetString(read.ReadBytes(read.ReadUInt16()));
    bool protocol = read.ReadByte() == 1 && read.ReadByte() == 4; ReadText(); string sentPassword = ReadText();
    int interval = read.ReadInt32(); string controlPassword = ReadText();
    Check(protocol && sentPassword == "synthetic-read-only-test" && interval == 250 && controlPassword.Length == 0,
        "ACC real UDP registration uses the existing listener and omits the command password");
    server.Send(Registration(), remote); client.Poll(now.AddMilliseconds(20));
    var types = new List<byte>(); for (int i = 0; i < 2; i++) types.Add(server.Receive(ref remote)[0]);
    Check(types.Order().SequenceEqual(new byte[] { 10, 11 }) && File.ReadAllBytes(temp).SequenceEqual(written),
        "ACC requests only entry-list/track metadata and leaves broadcasting.json unchanged");
}
catch (Exception ex) { Check(false, "ACC loopback exchange: " + ex.GetType().Name); }
finally { if (File.Exists(temp)) File.Delete(temp); }

// ACC's green flag after the formation lap sets the lap clock to zero while the count stays at 0. That restart is no lap
// ending early (LMU's habit): the first race lap of 109 s was refused as driven in 50 s on 26 October 2026.
{
    var tracker = new PitCrewSharp.Core.Recording.LapTracker();
    var at = new DateTime(2026, 10, 26, 10, 48, 50, DateTimeKind.Utc);
    TelemetryData Frame(float clock, int laps, float last = 0) => new()
    { GameState = GameState.IngamePlaying, CurrentLapTime = clock, LapsCompleted = laps, LastLapTime = last, LapValidityKnown = true };
    for (int i = 0; i <= 500; i++) tracker.Track(Frame(26 + i * 0.1f, 0), true, false, at.AddSeconds(i * 0.1));
    var green = at.AddSeconds(50.1);
    for (int i = 0; i <= 1092; i++) tracker.Track(Frame(i * 0.1f, 0), true, false, green.AddSeconds(i * 0.1));
    Check(tracker.NotDriven(Frame(0.05f, 1, 109.2f)) == null,
        "the first race lap after a formation lap counts as driven (clock restarted at the green flag, count unchanged)");

    var lmu = new PitCrewSharp.Core.Recording.LapTracker();
    for (int i = 0; i <= 900; i++) lmu.Track(Frame(i * 0.1f, 3), true, false, at.AddSeconds(i * 0.1));
    lmu.Track(Frame(0.02f, 3), true, false, at.AddSeconds(90.12));
    lmu.Track(Frame(0.04f, 3), true, false, at.AddSeconds(90.14));
    Check(lmu.NotDriven(Frame(0.06f, 4, 90.0f)) == null, "LMU's restart a few frames before the count still ends the lap it belongs to");
}

Console.WriteLine($"{passed} AC-family replay checks passed; {failed} failed.");
return failed == 0 ? 0 : 1;
