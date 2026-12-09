using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Leest Richard Burns Rally via de UDP-telemetrie van de NGP-plugin (RallySimFans). De indeling
/// komt uit de SDK die bij de plugin zit: Plugins\NGP\sdk\rbr.telemetry.data.TelemetryData.h,
/// "#pragma pack(1)", 664 bytes. Aanzetten: in RichardBurnsRally.ini onder [NGP]
/// udpTelemetry=1, en ons adres in udpTelemetryEndpoints (een lijst, dus naast een ander
/// programma dat al meeluistert). PitCrew luistert op 127.0.0.1:6777; 6776 is de standaard
/// die andere programma's (SimHub) al gebruiken.
///
/// Namen van proef of auto staan er niet in, alleen nummers: "RBR stage 41".
/// Temperaturen zijn in kelvin.
/// </summary>
public sealed class RbrUdpReader : ITelemetryReader, IRallyStageSource
{
    public string GameName => "Richard Burns Rally";
    public const int DefaultPort = 6777;
    public const int PacketSize = 664;
    public static readonly string[] ProcessNames = { "RichardBurnsRally_SSE", "RichardBurnsRally" };

    private const long SilenceMs = 10000;

    private readonly UdpLatestReceiver _receiver;
    private readonly Func<bool> _isGameRunning;
    private readonly RbrStageState _stage = new();
    private bool _isConnected;
    private TelemetryData? _lastFrame;

    public RbrUdpReader(int port = DefaultPort, Func<bool>? isGameRunning = null)
    {
        _receiver = new UdpLatestReceiver(port, PacketSize, "RBR");
        _isGameRunning = isGameRunning ?? IsGameProcessRunning;
    }

    public bool IsConnected => _isConnected;
    public bool TimesStages => true;
    /// <summary>Schade aan de dempers.</summary>
    public bool ReportsDamage => true;
    /// <summary>Hoe de demperschade gelezen wordt: "damage", "health" (omgedraaid) of "unknown". Voor het log.</summary>
    public string DamperReading => _stage.DamperHealth switch { true => "health", false => "damage", _ => "unknown" };
    public int Port => _receiver.Port;
    public string? LastConnectError => _receiver.LastError;
    public event EventHandler<bool>? ConnectionChanged;

    public bool TryConnect()
    {
        if (!_receiver.EnsureOpen()) return false;
        var (data, age) = _receiver.Latest;
        return data != null && age < SilenceMs;
    }

    public void Disconnect()
    {
        _receiver.Close();
        bool was = _isConnected;
        _isConnected = false;
        _lastFrame = null;
        _stage.Reset();
        if (was) ConnectionChanged?.Invoke(this, false);
    }

    public TelemetryData? ReadTelemetry()
    {
        if (!_receiver.IsOpen && (!_isGameRunning() || !_receiver.EnsureOpen())) return null;
        var (data, age) = _receiver.Latest;
        if (data == null || age >= SilenceMs)
        {
            var end = EndRide();
            if (end == null && !_isGameRunning()) _receiver.Close();
            return end;
        }
        if (!_isConnected)
        {
            _isConnected = true;
            ConnectionChanged?.Invoke(this, true);
        }
        var frame = Map(data, _stage);
        _lastFrame = frame;
        return frame;
    }

    private TelemetryData? EndRide()
    {
        var last = _lastFrame;
        _lastFrame = null;
        _stage.Reset();
        if (_isConnected)
        {
            _isConnected = false;
            ConnectionChanged?.Invoke(this, false);
        }
        if (last == null) return null;
        last.GameState = GameState.FrontEnd;
        last.Replay = null;
        last.Speed = 0;
        return last;
    }

    /// <summary>
    /// Wat de reader tussen pakketten onthoudt: de lengte van de proef (de grootste afstand tot het
    /// einde) en de eindtijd, want na de finish loopt de klok in het pakket gewoon door.
    /// </summary>
    public sealed class RbrStageState
    {
        public int StageIndex = -1;
        public float Length = float.NaN;
        public float FinishTime = float.NaN;
        /// <summary>
        /// De SDK legt damage_ van de dempers niet uit. Een nieuwe auto hoort 0 te geven; staan alle
        /// vier op 1, dan is het de gezondheid en wordt het omgedraaid. Null zolang dat niet te
        /// zeggen is: dan geldt het als schade, zoals de naam zegt.
        /// </summary>
        public bool? DamperHealth;

        public void Reset()
        {
            StageIndex = -1;
            Length = float.NaN;
            FinishTime = float.NaN;
            DamperHealth = null;
        }
    }

    // Offsets (bytes) volgens de SDK-header.
    private const int OStageIndex = 4, OProgress = 8, ORaceTime = 12, ODistanceToEnd = 20;
    private const int OSteering = 24, OThrottle = 28, OBrake = 32, OHandbrake = 36, OClutch = 40, OGear = 44;
    private const int OCarIndex = 56, OSpeed = 60, OPosX = 64, ORoll = 76, OPitch = 80, OYaw = 84;
    private const int OVelocities = 88, OAccelerations = 112, ORpm = 136, OCoolant = 144;
    private const int OSuspension = 152, SuspensionSize = 128;
    // Binnen één ophanging: dempers, remschijf en band.
    private const int SDamperDamage = 24, SBrakeTemperature = 36, STyrePressure = 44, STyreTemperature = 48,
        STyreSegments = 64;

    /// <summary>Zet een pakket om naar TelemetryData (AMS2-vorm). Openbaar voor de tests.</summary>
    public static TelemetryData Map(ReadOnlySpan<byte> data, RbrStageState stage)
    {
        if (data.Length < PacketSize) throw new ArgumentException("RBR packet is shorter than the 664-byte NGP SDK layout", nameof(data));
        var bytes = data[..PacketSize].ToArray();
        uint U(int o) => BitConverter.ToUInt32(bytes, o);
        int I(int o) => BitConverter.ToInt32(bytes, o);
        float F(int o)
        {
            float v = BitConverter.ToSingle(bytes, o);
            return float.IsFinite(v) ? v : 0f;
        }
        float Celsius(float kelvin) => kelvin > 0f ? MathF.Max(0f, kelvin - 273.15f) : 0f;

        int stageIndex = I(OStageIndex);
        float progress = F(OProgress);
        float raceTime = F(ORaceTime);
        float toEnd = F(ODistanceToEnd);
        if (stageIndex != stage.StageIndex)
        {
            stage.Reset();
            stage.StageIndex = stageIndex;
        }
        // Opnieuw gestart: de klok staat weer (bijna) op nul.
        if (!float.IsNaN(stage.FinishTime) && raceTime < stage.FinishTime - 1f) stage.FinishTime = float.NaN;
        // progress_ is geen afstand (gemeten 30-09: 564 aan het eind van een proef van 6,2 km, niet lineair);
        // de afstand tot het einde wel (m). De lengte is de grootste afstand tot het einde (bij de start).
        if (toEnd > 0f && (float.IsNaN(stage.Length) || toEnd > stage.Length)) stage.Length = toEnd;
        float distance = float.IsNaN(stage.Length) ? 0f : MathF.Max(0f, stage.Length - MathF.Max(0f, toEnd));
        bool finished = progress > 50f && toEnd <= 0f;
        if (finished && float.IsNaN(stage.FinishTime)) stage.FinishTime = raceTime;

        // Snelheid: uit de snelheidsvector (m/s); de speed-waarde is km/h of mph, naar de instelling.
        float surge = F(OVelocities), sway = F(OVelocities + 4), heave = F(OVelocities + 8);
        float speed = MathF.Sqrt(surge * surge + sway * sway + heave * heave);
        if (speed < 0.1f) speed = MathF.Abs(F(OSpeed)) / 3.6f;

        int gear = I(OGear);
        var t = new TelemetryData
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = U(0),
            GameState = GameState.IngamePlaying,
            SessionState = SessionState.TimeAttack,
            RaceState = RaceState.Racing,
            TrackName = $"RBR stage {stageIndex}",
            CarName = $"RBR car {I(OCarIndex)}",
            CarClass = "Rally",
            TrackLength = float.IsNaN(stage.Length) ? 0f : stage.Length,
            Position = 1,
            NumParticipants = 1,
            LapsCompleted = float.IsNaN(stage.FinishTime) ? 0 : 1,
            CurrentLap = float.IsNaN(stage.FinishTime) ? 1 : 2,
            LapDistance = distance,
            CurrentLapTime = raceTime,
            LastLapTime = float.IsNaN(stage.FinishTime) ? -1f : stage.FinishTime,
            BestLapTime = -1f,
            PersonalBestLapTime = -1f,
            WorldBestLapTime = -1f,
            Sector1Time = -1f,
            Sector2Time = -1f,
            Sector3Time = -1f,
            Steering = Math.Clamp(F(OSteering), -1f, 1f),
            Throttle = Math.Clamp(F(OThrottle), 0f, 1f),
            Brake = Math.Clamp(F(OBrake), 0f, 1f),
            Handbrake = Math.Clamp(F(OHandbrake), 0f, 1f),
            Clutch = Math.Clamp(F(OClutch), 0f, 1f),
            // RBR telt 0 = achteruit, 1 = vrij, 2 = eerste versnelling.
            Gear = gear <= 0 ? -1 : gear - 1,
            Speed = speed,
            RPM = F(ORpm),
            WaterTemp = Celsius(F(OCoolant)),
            WorldPosition = new[] { F(OPosX), F(OPosX + 4), F(OPosX + 8) },
            Orientation = new[] { F(OPitch), F(OYaw), F(ORoll) },
            // AMS2-assen: +x links, +y omhoog, +z achteruit.
            LocalVelocity = new[] { sway, heave, -surge },
            LocalAcceleration = new[] { F(OAccelerations + 4), F(OAccelerations + 8), -F(OAccelerations) },
        };
        // Ophangingen in het pakket: LF, RF, LB, RB = PitCrew FL FR RL RR.
        var damper = new float[4];
        for (int w = 0; w < 4; w++) damper[w] = Math.Clamp(F(OSuspension + w * SuspensionSize + SDamperDamage), 0f, 1f);
        if (stage.DamperHealth == null)
        {
            if (damper.All(d => d >= 0.99f)) stage.DamperHealth = true;
            else if (raceTime is > 0f and < 2f && damper.All(d => d <= 0.01f)) stage.DamperHealth = false;
        }
        for (int w = 0; w < 4; w++)
        {
            int s = OSuspension + w * SuspensionSize;
            t.SuspensionDamage[w] = stage.DamperHealth == true ? 1f - damper[w] : damper[w];
            t.BrakeTemp[w] = Celsius(F(s + SBrakeTemperature));
            t.TyrePressure[w] = F(s + STyrePressure);
            t.TyreTemp[w] = Celsius(F(s + STyreTemperature));
            t.TyreTempCenter[w] = t.TyreTemp[w];
            float wear = 0f;
            for (int seg = 0; seg < 8; seg++) wear += F(s + STyreSegments + seg * 8 + 4);
            t.TyreWear[w] = Math.Clamp(wear / 8f, 0f, 1f);
        }
        t.TrackLimits = ReadSourceChannels(bytes, t.Timestamp, stageIndex, I(OCarIndex));
        t.Replay = new ReplayTelemetry
        {
            // NGP's 664-byte wire layout has no replay-mode flag, and its current documented provider emits only in GAME
            // mode. These same-packet observations do not make an RBR replay feed available; that needs another source.
            Active = null,
            PositionSeconds = float.IsFinite(BitConverter.ToSingle(bytes, ORaceTime)) && raceTime >= 0 ? raceTime : null,
            TimelineId = "rbr-stage:" + stageIndex,
            FocusId = "rbr-car:" + I(OCarIndex),
            FocusWorldPosition = t.WorldPosition,
            VehicleTelemetryAvailable = new[] { OPosX, OPosX + 4, OPosX + 8, OVelocities, OVelocities + 4, OVelocities + 8 }
                .All(o => float.IsFinite(BitConverter.ToSingle(bytes, o))),
            InputsAvailable = new[] { OSteering, OThrottle, OBrake }.All(o => float.IsFinite(BitConverter.ToSingle(bytes, o))),
            // Wheel temperatures and wear are present; wheel angular speed is not. No lock-up diagnosis from zeroes.
            WheelTelemetryAvailable = false,
        };
        return t;
    }

    private static readonly (string Name, int Offset)[] RawFloatFields =
    [
        ("stage_.progress_", 8), ("stage_.raceTime_", 12), ("stage_.driveLineLocation_", 16), ("stage_.distanceToEnd_", 20),
        ("control_.footbrakePressure_", 48), ("control_.handbrakePressure_", 52),
        ("car_.speed_", 60), // kph or mph according to the game's setting; no guessed conversion here.
        ("car_.velocities_.surge_", 88), ("car_.velocities_.sway_", 92), ("car_.velocities_.heave_", 96),
        ("car_.velocities_.roll_", 100), ("car_.velocities_.pitch_", 104), ("car_.velocities_.yaw_", 108),
        ("car_.accelerations_.surge_", 112), ("car_.accelerations_.sway_", 116), ("car_.accelerations_.heave_", 120),
        ("car_.accelerations_.roll_", 124), ("car_.accelerations_.pitch_", 128), ("car_.accelerations_.yaw_", 132),
        ("car_.engine_.radiatorCoolantTemperature_", 140), ("car_.engine_.engineCoolantTemperature_", 144),
        ("car_.engine_.engineTemperature_", 148),
    ];
    private static readonly (string Name, int Offset)[] RawWheelFloats =
    [
        ("springDeflection_", 0), ("rollbarForce_", 4), ("springForce_", 8), ("damperForce_", 12), ("strutForce_", 16),
        ("damper_.damage_", 24), ("damper_.pistonVelocity_", 28),
        ("wheel_.brakeDisk_.layerTemperature_", 32), ("wheel_.brakeDisk_.temperature_", 36), ("wheel_.brakeDisk_.wear_", 40),
        ("wheel_.tire_.pressure_", 44), ("wheel_.tire_.temperature_", 48),
        ("wheel_.tire_.carcassTemperature_", 52), ("wheel_.tire_.treadTemperature_", 56),
    ];

    private static TrackLimitTelemetry ReadSourceChannels(byte[] bytes, DateTime observedAt, int stageId, int carId)
    {
        static double? Finite(float value) => float.IsFinite(value) ? value : null;
        void Raw(Dictionary<string, double> channels, string name, int offset)
        {
            float value = BitConverter.ToSingle(bytes, offset);
            if (float.IsFinite(value)) channels[name] = value;
        }
        var result = new TrackLimitTelemetry
        {
            Source = "RBR NGP UDP", SourceVersion = "TelemetryData pack(1), 664 bytes",
            ObservedAtUtc = observedAt, SourceSequence = BitConverter.ToUInt32(bytes, 0),
            SourceTimeSeconds = Finite(BitConverter.ToSingle(bytes, ORaceTime)),
            TrackId = stageId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CarId = carId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Wheels = new WheelTrackTelemetry[4],
            // This wire format has no legal boundary, surface validity, lap validity or cut verdict.
        };
        result.Channels["stage_.index_"] = stageId;
        result.Channels["car_.index_"] = carId;
        foreach (var (name, offset) in RawFloatFields) Raw(result.Channels, name, offset);
        for (int wheelIndex = 0; wheelIndex < 4; wheelIndex++)
        {
            int offset = OSuspension + wheelIndex * SuspensionSize;
            var wheel = new WheelTrackTelemetry();
            foreach (var (name, field) in RawWheelFloats) Raw(wheel.Channels, name, offset + field);
            wheel.Channels["helperSpringIsActive_"] = BitConverter.ToInt32(bytes, offset + 20);
            wheel.Channels["wheel_.tire_.currentSegment_"] = BitConverter.ToUInt32(bytes, offset + 60);
            for (int segment = 0; segment < 8; segment++)
            {
                Raw(wheel.Channels, $"wheel_.tire_.segment{segment + 1}_.temperature_", offset + STyreSegments + segment * 8);
                Raw(wheel.Channels, $"wheel_.tire_.segment{segment + 1}_.wear_", offset + STyreSegments + segment * 8 + 4);
            }
            result.Wheels[wheelIndex] = wheel;
        }
        return result;
    }

    public static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ProcessNames);

    public void Dispose() => Disconnect();
}
