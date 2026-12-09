using System.IO.MemoryMappedFiles;
using System.Text;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// ACC's own graphics layout (Kunos Shared Memory v1.8.12), not the original AC layout after byte 256. Physics refers to
/// the player's car, not the replay camera. An optional existing Broadcasting configuration supplies the field (names,
/// places, laps), the session phase and, in a replay, the replay time. Configuration is read only; no passwords, endpoints
/// or configuration contents are logged.
///
/// Offsets checked 26 October 2026 against the official v1.8.12 document and two independent readers, after the first
/// ACC race (Zandvoort, 25 cars) recorded lap distance 0 all race, a "sector" of 75545 (the last sector time in ms), fuel 0,
/// "driving into the pits" for every frame and the world position at 0,0,0: from currentSectorIndex on, every graphics field
/// was read 4 bytes too far, and maxFuel 4 bytes too far in the static page. Jack had no corners, Carlo no fuel, Fred no field.
/// </summary>
public sealed class AcCompetizioneSharedMemoryReader : ITelemetryReader
{
    public string GameName => "Assetto Corsa Competizione";
    public static readonly string[] ProcessNames = { "AC2-Win64-Shipping" };
    public static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ProcessNames);
    public const int PhysicsBytes = 800, GraphicsBytes = 1588, StaticBytes = 820;
    private readonly Func<bool> _isGameRunning;
    private readonly AccBroadcastClient _broadcast;
    private readonly MemoryMappedFile?[] _files = new MemoryMappedFile?[3];
    private readonly MemoryMappedViewAccessor?[] _views = new MemoryMappedViewAccessor?[3];
    private bool _connected;
    private bool _pitStopSeen;   // in the pit box during this visit to the pit lane: the car is on its way out
    private byte[]? _livePhysics;   // the physics page of the last live frame, for a pause
    private TelemetryData? _last;
    public bool IsConnected => _connected;
    public event EventHandler<bool>? ConnectionChanged;

    public AcCompetizioneSharedMemoryReader(Func<bool>? isGameRunning = null, string? broadcastConfigPath = null)
    {
        _isGameRunning = isGameRunning ?? IsGameProcessRunning;
        _broadcast = new AccBroadcastClient(broadcastConfigPath);
    }

    public bool TryConnect() => ReadTelemetry() != null;

    public TelemetryData? ReadTelemetry()
    {
        if (!_isGameRunning())
        {
            var last = _last;
            Disconnect();
            if (last != null) { last.GameState = GameState.FrontEnd; last.Replay = new() { Active = false }; }
            return last;
        }
        var now = DateTime.UtcNow;
        _broadcast.Poll(now);
        TelemetryData? frame = null;
        try
        {
            if (Open())
            {
                byte[] p = Read(0, PhysicsBytes), g = Read(1, GraphicsBytes);
                // Paused, ACC's physics page reads empty: Carlo saw a dry tank and started the race over at every pause
                // (26 October 2026, three times in one race). The car stands where it stood, so its last live physics hold.
                int status = g.Length >= 8 ? BitConverter.ToInt32(g, 4) : 0;
                if (status == 2) _livePhysics = p;
                else if (status == 3 && _livePhysics != null) p = _livePhysics;
                frame = Map(p, g, Read(2, StaticBytes), _broadcast.TrackLength);
                if (frame != null) NoteTyreZones(p, frame);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { CloseMaps(); }
        frame ??= new TelemetryData();
        bool broadcast = _broadcast.Apply(frame, now);
        if (!broadcast && _broadcast.ApplyLive(frame, now)) PlaceField(frame);
        TrackPitVisit(frame);
        bool usable = frame.GameState is GameState.IngamePlaying or GameState.IngameReplay or GameState.IngamePaused
            && frame.TrackName.Length > 0;
        if (!usable && !broadcast) { Connected(false); return null; }
        Connected(true);
        _last = frame;
        return frame;
    }

    /// <summary>
    /// The field's places in the world from shared memory, by car id, instead of Broadcasting's: those come four times a
    /// second and flat (height 0), so the spotter's glow jumped in steps and a car on a slope could be "not level" with you.
    /// A car shared memory does not list keeps Broadcasting's place, at the player's height.
    /// </summary>
    public static void PlaceField(TelemetryData t)
    {
        if (t.Participants.Length == 0) return;
        var places = t.OtherCars.ToDictionary(c => c.Id, c => c);
        float height = t.WorldPosition is { Length: >= 3 } me ? me[1] : 0;
        foreach (var p in t.Participants)
        {
            if (places.TryGetValue(p.VehicleId, out var c)) p.WorldPosition = new[] { c.X, c.Y, c.Z };
            else if (p.Name == t.PlayerName && t.WorldPosition is { Length: >= 3 }) p.WorldPosition = (float[])t.WorldPosition.Clone();
            else if (p.WorldPosition is { Length: >= 3 }) p.WorldPosition[1] = height;
        }
    }

    /// <summary>ACC says "in the pit lane" and "in the pit box"; the lane after the box is the way out.</summary>
    private void TrackPitVisit(TelemetryData t)
    {
        if (t.PitMode == PitMode.InPit) _pitStopSeen = true;
        else if (t.PitMode == PitMode.None) _pitStopSeen = false;
        else if (t.PitMode == PitMode.DrivingIntoPits && _pitStopSeen) t.PitMode = PitMode.DrivingOutOfPits;
    }

    private bool Open()
    {
        if (_views[0] != null) return true;
        try
        {
            var names = new[] { @"Local\acpmf_physics", @"Local\acpmf_graphics", @"Local\acpmf_static" };
            for (int i = 0; i < 3; i++)
            {
                _files[i] = SharedMemoryMap.OpenRead(names[i]);
                _views[i] = _files[i]!.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { CloseMaps(); return false; }
    }

    private byte[] Read(int index, int maximum)
    {
        SharedMemoryMap.Refresh(_files[index]);
        var view = _views[index]!;
        var bytes = new byte[(int)Math.Min(maximum, view.Capacity)];
        view.ReadArray(0, bytes, 0, bytes.Length);
        return bytes;
    }

    /// <summary>
    /// ACC's tread temperatures (tyreTempI/M/O at 368/384/400) where the game fills them, else the core temperature in every
    /// zone. The official document says "not shown in ACC" for the three, and the owner sees three zones in colour in the game
    /// (26 October 2026): which it is shows in sync.log after a drive (TyreZonesNote). With one temperature per tyre the zones
    /// are flat, and Carlo then gives no camber or pressure advice from them (StintData.FlatTread), as for AC EVO.
    /// </summary>
    public static bool TreadZonesGiven(byte[] p)
    {
        if (p.Length < 416) return false;
        bool varied = false;
        for (int w = 0; w < 4; w++)
        {
            float i = BitConverter.ToSingle(p, 368 + w * 4), m = BitConverter.ToSingle(p, 384 + w * 4), o = BitConverter.ToSingle(p, 400 + w * 4);
            if (!(i is > 5 and < 200 && m is > 5 and < 200 && o is > 5 and < 200)) return false;
            varied |= MathF.Abs(i - m) > 0.05f || MathF.Abs(o - m) > 0.05f;
        }
        return varied;
    }

    /// <summary>One tread zone as AMS2 gives them (left and right as seen from the car, as AC's reader): on the left wheels the
    /// left zone is the outer one, on the right wheels the inner one; null is the middle.</summary>
    private static float[] Zone(byte[] p, bool? left)
    {
        bool given = TreadZonesGiven(p);
        var zone = new float[4];
        for (int w = 0; w < 4; w++)
        {
            bool leftWheel = w is 0 or 2;
            int offset = left switch { null => 384, true => leftWheel ? 400 : 368, false => leftWheel ? 368 : 400 };
            float value = BitConverter.ToSingle(p, given ? offset + w * 4 : 152 + w * 4);
            zone[w] = float.IsFinite(value) ? value : 0;
        }
        return zone;
    }

    /// <summary>What the game gives for the tyres' tread, once a car is moving with warm tyres; for the log.</summary>
    public string? TyreZonesNote { get; private set; }

    private void NoteTyreZones(byte[] p, TelemetryData t)
    {
        if (TyreZonesNote != null || t.GameState != GameState.IngamePlaying || t.Speed < 15 || t.TyreTemp is not [> 30, ..]) return;
        string F(int o) => BitConverter.ToSingle(p, o).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        TyreZonesNote = (TreadZonesGiven(p) ? "inner/middle/outer from the game" : "one temperature per tyre (inner/middle/outer not filled)")
                        + $": FL inner {F(368)}, middle {F(384)}, outer {F(400)}, core {F(152)}";
    }

    /// <summary>
    /// Lap length in metres of ACC's tracks, by the name in the static page (lower case, no separators, without a season
    /// suffix such as _2019). ACC's own trackSplineLength is "not used in ACC"; Broadcasting gives the length too, but only when
    /// it is switched on, and Jack's corner map of a track has to be in the same metres every session.
    /// </summary>
    private static readonly Dictionary<string, float> TrackLengths = new()
    {
        ["monza"] = 5793, ["zolder"] = 4011, ["brandshatch"] = 3908, ["silverstone"] = 5891, ["paulricard"] = 5770,
        ["misano"] = 4226, ["spa"] = 7004, ["nurburgring"] = 5137, ["barcelona"] = 4655, ["hungaroring"] = 4381,
        ["zandvoort"] = 4259, ["kyalami"] = 4522, ["mountpanorama"] = 6213, ["suzuka"] = 5807, ["lagunaseca"] = 3602,
        ["imola"] = 4959, ["oultonpark"] = 4307, ["donington"] = 4020, ["snetterton"] = 4779, ["cota"] = 5513,
        ["indianapolis"] = 4167, ["watkinsglen"] = 5552, ["valencia"] = 4005, ["redbullring"] = 4318,
        ["nurburgring24h"] = 25378,
    };

    /// <summary>The lap length of an ACC track by its static-page name, 0 when unknown.</summary>
    public static float TrackLengthFor(string track)
    {
        var key = new string(System.Text.RegularExpressions.Regex.Replace(track.Trim().ToLowerInvariant(), @"_(19|20)\d\d$", "")
            .Where(char.IsLetterOrDigit).ToArray());
        return TrackLengths.TryGetValue(key, out var length) ? length : 0f;
    }

    /// <summary>
    /// Maps official ACC bytes; unexported replay physics and the unused spline length remain unavailable.
    /// <paramref name="fallbackLength"/>: Broadcasting's track length, used for a track <see cref="TrackLengthFor"/> does not know.
    /// </summary>
    public static TelemetryData? Map(byte[] p, byte[] g, byte[] s, float fallbackLength = 0)
    {
        if (p.Length < PhysicsBytes || g.Length < 1420 || s.Length < 424) return null;
        int I(byte[] b, int o) => o + 4 <= b.Length ? BitConverter.ToInt32(b, o) : 0;
        float F(byte[] b, int o) => o + 4 <= b.Length && float.IsFinite(BitConverter.ToSingle(b, o)) ? BitConverter.ToSingle(b, o) : 0;
        float[] V(byte[] b, int o, int n) => Enumerable.Range(0, n).Select(i => F(b, o + i * 4)).ToArray();
        string W(int o, int n) => Encoding.Unicode.GetString(s, o, Math.Min(n * 2, s.Length - o)).Split('\0')[0].Trim();
        int status = I(g, 4);
        string track = W(134, 33);
        if (status is < 1 or > 3 || track.Length == 0) return null;
        bool replay = status == 1;
        // SPageFileGraphic: activeCars 252, carCoordinates[60][3] 256, carID[60] 976, playerCarID 1216
        int count = Math.Clamp(I(g, 252), 0, 60), playerId = I(g, 1216);
        float[] world = new float[3];
        var others = new List<CarPosition>();
        for (int i = 0; i < count; i++)
        {
            int id = I(g, 976 + i * 4);
            var pos = V(g, 256 + i * 12, 3);
            if (id == playerId) world = pos;
            else others.Add(new CarPosition("ACC:" + id, pos[0], pos[1], pos[2]));
        }
        float fuel = F(p, 12), capacity = F(s, 416);
        float bias = F(p, 564);
        float length = TrackLengthFor(track);
        if (length <= 0 && fallbackLength > 0) length = fallbackLength;
        float spline = Math.Clamp(F(g, 248), 0f, 1f);
        var t = new TelemetryData
        {
            SequenceNumber = (uint)I(g, 0),
            GameState = status == 1 ? GameState.IngameReplay : status == 3 ? GameState.IngamePaused : GameState.IngamePlaying,
            SessionState = I(g, 8) switch { 1 or 8 => SessionState.Qualify, 2 => SessionState.Race, 3 or 4 or 7 => SessionState.TimeAttack, _ => SessionState.Practice },
            RaceState = status == 3 ? RaceState.NotStarted : RaceState.Racing,
            TrackName = track, CarName = W(68, 33), PlayerName = (W(200, 33) + " " + W(266, 33)).Trim(),
            // ACC declares trackSplineLength unused and numberOfLaps a duplicate of completedLaps, not a race length.
            TrackLength = length, LapDistance = length > 0 ? spline * length : 0, NumParticipants = count,
            Position = Math.Max(0, I(g, 136)), LapsCompleted = Math.Max(0, I(g, 132)), CurrentLap = Math.Max(0, I(g, 132)) + 1,
            CurrentLapTime = Math.Max(0, I(g, 140)) / 1000f, LastLapTime = Math.Max(0, I(g, 144)) / 1000f,
            BestLapTime = Math.Max(0, I(g, 148)) / 1000f, CurrentSector = Math.Max(0, I(g, 164)),
            NumSectors = Math.Max(0, I(s, 400)),
            // The verdict while the lap runs. Not LapValidityKnown: a reader that sets it must also give the verdict on the
            // lap that just ended (PreviousLapValid), which ACC does not, and every lap of the race was then stored invalid.
            LapInvalidated = I(g, 1408) == 0,
            // The game's own gaps are not passed on: in a 36-minute race at Spa (11 November 2026) "gap ahead" read nothing for
            // two laps and then stood at 0.634 s from lap 3 to the flag, whoever was ahead, and "gap behind" never left zero.
            // The HUD then measures the gaps itself from the field's timing points (MainWindow.FieldGaps), as Fred does.
            SplitTimeAhead = 0, SplitTimeBehind = 0,
            SessionTimeRemaining = Math.Max(0, F(g, 152)) / 1000f,
            Speed = Math.Max(0, F(p, 28)) / 3.6f, RPM = Math.Max(0, I(p, 20)), MaxRPM = Math.Max(0, I(s, 412)),
            Gear = I(p, 16) - 1, Throttle = Math.Clamp(F(p, 4), 0, 1), Brake = Math.Clamp(F(p, 8), 0, 1),
            Steering = Math.Clamp(F(p, 24), -1, 1), Clutch = 1 - Math.Clamp(F(p, 364), 0, 1),
            ABSActive = I(p, 676) != 0, BrakeBias = bias is >= 0 and <= 1 ? bias * 100 : 0,
            FuelCapacity = capacity, FuelLevel = capacity > 0 ? Math.Clamp(fuel / capacity, 0, 1) : 0,
            TyrePressure = V(p, 88, 4), TyreRPS = V(p, 104, 4), TyreTemp = V(p, 152, 4), BrakeTemp = V(p, 348, 4),
            TyreTempLeft = Zone(p, left: true), TyreTempCenter = Zone(p, left: null), TyreTempRight = Zone(p, left: false),
            SuspensionTravel = V(p, 184, 4), AmbientTemp = F(p, 288), TrackTemp = F(p, 292), WaterTemp = F(p, 712),
            // numberOfTyresOut, after carDamage[5] as in AC's physics page: the server's off-track measure for ACC
            TyresOut = I(p, 244) is >= 0 and <= 4 ? I(p, 244) : -1,
            // Grip per wheel (26 October 2026): slipAngle 656, wheelLoad 72, camberRAD 168. The document calls the last two
            // unused in ACC; the GripChannels line in sync.log says what a drive shows.
            TyreSlipAngle = V(p, 656, 4), TyreLoad = V(p, 72, 4), TyreCamber = V(p, 168, 4).Select(r => r * (180f / MathF.PI)).ToArray(),
            TyreAligningTorque = V(p, 592, 4),   // mz, the force feedback's main ingredient (the document: not used in ACC)
            WindSpeed = Math.Max(0, F(g, 1248)), RainDensity = Math.Clamp(I(g, 1560), 0, 5) / 5f,
            WorldPosition = world, WorldVelocity = V(p, 32, 3), OtherCars = others.ToArray(),
            // Kunos' world is the mirror image of AMS2's, as AC EVO's (measured there 22 October); in ACC the spotter and its
            // glow had left and right the wrong way round (the owner, 26 October)
            WorldMirrored = true,
            LocalVelocity = new[] { F(p, 568), F(p, 572), -F(p, 576) },
            // localAngularVel at 296, as in AC's physics page (between roadTemp 292 and finalFF 308), rad/s, [1] the yaw rate:
            // without it Jack's over- and understeer and Carlo's countersteer count never fired in ACC (10 November 2026).
            AngularVelocity = new[] { F(p, 296), F(p, 300), F(p, 304) } is var spin && spin.All(float.IsFinite) ? spin : new float[3],
            // finalFF at 308, right after localAngularVel: the force feedback signal, scale unproven (TelemetryData.SteeringForceRaw)
            SteeringForceRaw = F(p, 308),
            LocalAcceleration = new[] { F(p, 44) * 9.81f, F(p, 48) * 9.81f, -F(p, 52) * 9.81f },
            // isInPit 160 is the pit box, isInPitLane 1236 the lane (the reader tells the way in from the way out)
            PitMode = I(g, 160) != 0 ? PitMode.InPit : I(g, 1236) != 0 ? PitMode.DrivingIntoPits : PitMode.None,
            HighestFlag = I(g, 1224) switch
            {
                1 => FlagColour.Blue, 2 => FlagColour.Yellow, 3 => FlagColour.Black, 4 => FlagColour.WhiteSlowCar,
                5 => FlagColour.Chequered, 6 => FlagColour.BlackAndWhite, 7 => FlagColour.Green, 8 => FlagColour.BlackOrangeCircle,
                _ => FlagColour.None,
            },
            ViewingOtherCar = replay, // no camera identity in shared memory: never match replay physics to it
            Replay = new ReplayTelemetry
            {
                Active = status == 3 ? null : replay,
                // The player row is useful as an anonymous picture-motion source, but is not proof of camera focus.
                FocusId = "",
                VehicleTelemetryAvailable = false, InputsAvailable = false, WheelTelemetryAvailable = false,
            },
        };
        return t;
    }

    private void Connected(bool value)
    { if (_connected != value) { _connected = value; ConnectionChanged?.Invoke(this, value); } }
    private void CloseMaps()
    {
        for (int i = 0; i < 3; i++) { _views[i]?.Dispose(); _files[i]?.Dispose(); _views[i] = null; _files[i] = null; }
    }
    public void Disconnect() { CloseMaps(); _broadcast.Reset(); _last = null; _livePhysics = null; _pitStopSeen = false; Connected(false); }
    public void Dispose() { Disconnect(); _broadcast.Dispose(); }
}
