using System.Runtime.InteropServices;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Een reader die zelf rallyproeven timet: tijd, afstand en lengte van de proef staan in de
/// telemetrie (CurrentLapTime, LapDistance, TrackLength), en een uitgereden proef is een
/// voltooide "ronde" (LapsCompleted, LastLapTime).
/// </summary>
public interface IRallyStageSource
{
    /// <summary>Nu een proef (true), of rondjes zoals rallycross (false: dat is een race).</summary>
    bool TimesStages { get; }
    /// <summary>Geeft de game schade door? Zo niet, dan zegt de HUD niets over de staat van de auto.</summary>
    bool ReportsDamage { get; }
}

/// <summary>
/// Wat een game over de rallyproef zelf vertelt, naast tijd en afstand: de navigator en het terugzetten
/// op de weg. Alleen BeamNG (de rallymissies, PCB5).
/// </summary>
public interface IRallyCodriverSource
{
    /// <summary>De laatste notitie die de navigator voorlas, bv. "left 4 tightens"; leeg zonder.</summary>
    string LastPacenote { get; }
    /// <summary>Keren teruggezet op de weg in deze proef.</summary>
    int Recoveries { get; }
}

/// <summary>
/// Leest DiRT Rally 2.0 via de UDP-telemetrie van de game (het oude Codemasters-formaat met
/// extradata="3": 66 floats, 264 bytes). Aanzetten gebeurt in de game-instellingen
/// (Documents\My Games\DiRT Rally 2.0\hardwaresettings\hardware_settings_config.xml, regel
/// &lt;udp enabled="true" extradata="3" port="..."/&gt;); PitCrew luistert op de poort die daar staat.
///
/// De game zegt niets over namen: geen auto, geen proef. Een proef is te herkennen aan zijn lengte
/// (die staat erin, tot op de meter), dus die wordt de naam: "DR2 stage 10840 m".
/// Rallycross heeft meer dan één ronde (total_laps): dat is een race, geen proef.
/// </summary>
public sealed class DirtRally2UdpReader : ITelemetryReader, IRallyStageSource
{
    public string GameName => "DiRT Rally 2.0";
    public const int DefaultPort = 20777;
    public const int PacketSize = 264;
    public static readonly string[] ProcessNames = { "dirtrally2" };

    // Pauzemenu en laadschermen: de game stuurt dan niets. Pas na zo lang stilte is de rit voorbij.
    private const long SilenceMs = 10000;

    private readonly UdpLatestReceiver _receiver;
    private readonly Func<bool> _isGameRunning;
    private bool _isConnected;
    private TelemetryData? _lastFrame;
    private uint _sequence;

    public DirtRally2UdpReader(int port = DefaultPort, Func<bool>? isGameRunning = null)
    {
        _receiver = new UdpLatestReceiver(port, PacketSize, "DR2");
        _isGameRunning = isGameRunning ?? IsGameProcessRunning;
    }

    public bool IsConnected => _isConnected;
    public bool TimesStages => _lastFrame is not { LapsInEvent: > 1 };
    /// <summary>Het pakket heeft geen schadewaarden.</summary>
    public bool ReportsDamage => false;
    public int Port => _receiver.Port;
    public event EventHandler<bool>? ConnectionChanged;

    /// <summary>Waarom er niets binnenkomt: poort bezet, of pakketten in een ander formaat.</summary>
    public string? LastConnectError =>
        _receiver.LastError ?? (_receiver.ShortPackets > 0 && _receiver.PacketsReceived == 0
            ? "extradata moet 3 zijn in hardware_settings_config.xml" : null);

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
        var frame = Map(data, ++_sequence);
        _lastFrame = frame;
        return frame;
    }

    private TelemetryData? EndRide()
    {
        var last = _lastFrame;
        _lastFrame = null;
        if (_isConnected)
        {
            _isConnected = false;
            ConnectionChanged?.Invoke(this, false);
        }
        if (last == null) return null;
        last.GameState = GameState.FrontEnd;
        last.Speed = 0;
        return last;
    }

    // Veldnummers in het pakket (floats).
    private const int RunTime = 0, LapTime = 1, Distance = 2, PosX = 4, PosY = 5, PosZ = 6, SpeedMs = 7,
        VelX = 8, VelY = 9, VelZ = 10, RightX = 11, RightY = 12, RightZ = 13, FwdX = 14, FwdY = 15, FwdZ = 16,
        SuspRl = 17, SuspVelRl = 21, WheelSpeedRl = 25, Throttle = 29, Steering = 30, Brakes = 31, Clutch = 32,
        Gear = 33, GLat = 34, GLon = 35, Rpm = 37, CarPos = 39, Fuel = 45, FuelCapacity = 46, Sector = 48,
        Sector1 = 49, Sector2 = 50, BrakeTempRl = 51, TyrePressRl = 55, LapsCompleted = 59, TotalLaps = 60, TrackLength = 61,
        LastLapTime = 62, MaxRpm = 63, MaxGears = 65;

    /// <summary>Zet een pakket om naar TelemetryData (AMS2-vorm). Openbaar voor de tests.</summary>
    public static TelemetryData Map(ReadOnlySpan<byte> data, uint sequence)
    {
        if (data.Length < PacketSize) throw new ArgumentException("DR2 packet is shorter than the 264-byte extradata=3 format", nameof(data));
        var f = MemoryMarshal.Cast<byte, float>(data[..PacketSize]).ToArray();
        float F(int i) => float.IsFinite(f[i]) ? f[i] : 0f;
        // Wielen in het pakket: achter links, achter rechts, voor links, voor rechts. PitCrew: FL FR RL RR.
        float[] Wheels(int first) => new[] { F(first + 2), F(first + 3), F(first), F(first + 1) };

        float trackLength = F(TrackLength);
        int laps = (int)MathF.Round(F(LapsCompleted));
        int totalLaps = Math.Max(0, (int)MathF.Round(F(TotalLaps)));
        bool rallycross = totalLaps > 1;
        float lastLap = F(LastLapTime);
        int gear = (int)MathF.Round(F(Gear));
        if (gear == 10 || gear < 0) gear = -1; // de game geeft 10 (soms -1) voor de achteruit

        var velocity = new[] { F(VelX), F(VelY), F(VelZ) };
        var right = new[] { F(RightX), F(RightY), F(RightZ) };
        var forward = new[] { F(FwdX), F(FwdY), F(FwdZ) };
        float Dot(float[] a, float[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

        var t = new TelemetryData
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = sequence,
            // Zonder lengte is er geen proef geladen: de uitslag na de finish en de menu's sturen nog door.
            // Als rijden gezien gaf dat na elke proef een lege sessie "DR2 stage" (30-09).
            GameState = trackLength > 0 ? GameState.IngamePlaying : GameState.FrontEnd,
            SessionState = rallycross ? SessionState.Race : SessionState.TimeAttack,
            RaceState = RaceState.Racing,
            TrackName = (rallycross ? "DR2 rallycross" : "DR2 stage") + (trackLength > 0 ? $" {trackLength:0} m" : ""),
            CarName = "DR2 car",
            CarClass = "Rally",
            TrackLength = trackLength,
            Position = Math.Max(1, (int)MathF.Round(F(CarPos))),
            NumParticipants = 1,
            LapsCompleted = laps,
            CurrentLap = laps + 1,
            LapsInEvent = (uint)totalLaps,
            LapDistance = F(Distance),
            CurrentSector = (int)MathF.Round(F(Sector)),
            CurrentLapTime = F(LapTime),
            LastLapTime = laps > 0 && lastLap > 0 ? lastLap : -1f,
            BestLapTime = -1f,
            PersonalBestLapTime = -1f,
            WorldBestLapTime = -1f,
            Sector1Time = F(Sector1) > 0 ? F(Sector1) : -1f,
            Sector2Time = F(Sector2) > 0 ? F(Sector2) : -1f,
            Sector3Time = -1f,
            Throttle = Math.Clamp(F(Throttle), 0f, 1f),
            Brake = Math.Clamp(F(Brakes), 0f, 1f),
            Clutch = Math.Clamp(F(Clutch), 0f, 1f),
            Steering = Math.Clamp(F(Steering), -1f, 1f),
            Speed = MathF.Abs(F(SpeedMs)),
            RPM = F(Rpm) * 10f,           // de game stuurt toeren gedeeld door tien
            MaxRPM = F(MaxRpm) * 10f,
            Gear = gear,
            NumGears = (int)MathF.Round(F(MaxGears)),
            FuelCapacity = F(FuelCapacity) > 0 ? F(FuelCapacity) : 0f,
            FuelLevel = F(FuelCapacity) > 0 ? Math.Clamp(F(Fuel) / F(FuelCapacity), 0f, 1f) : 0f,
            WorldPosition = new[] { F(PosX), F(PosY), F(PosZ) },
            WorldVelocity = velocity,
            // AMS2-assen: +x links, +y omhoog, +z achteruit.
            LocalVelocity = new[] { -Dot(velocity, right), velocity[1], -Dot(velocity, forward) },
            LocalAcceleration = new[] { -F(GLat) * 9.81f, 0f, -F(GLon) * 9.81f },
            Orientation = new[] { MathF.Asin(Math.Clamp(forward[1], -1f, 1f)), MathF.Atan2(forward[0], forward[2]),
                                  MathF.Asin(Math.Clamp(right[1], -1f, 1f)) },
        };
        t.SuspensionTravel = Wheels(SuspRl);
        t.SuspensionVelocity = Wheels(SuspVelRl);
        t.BrakeTemp = Wheels(BrakeTempRl);
        t.TyrePressure = Wheels(TyrePressRl);
        var wheelSpeed = Wheels(WheelSpeedRl);
        for (int w = 0; w < 4; w++) t.TyreRPS[w] = -wheelSpeed[w] / 0.32f; // rad/s bij een rallywiel van ~0,32 m
        t.TrackLimits = ReadSourceChannels(f, t.Timestamp);
        return t;
    }

    private static readonly string[] RawSlotNames = Enumerable.Range(0, 66).Select(i => $"extradata3.float[{i}]").ToArray();

    private static TrackLimitTelemetry ReadSourceChannels(float[] values, DateTime observedAt)
    {
        var result = new TrackLimitTelemetry
        {
            Source = "DiRT Rally 2.0 UDP", SourceVersion = "Legacy extradata=3, 66 float32 values",
            ObservedAtUtc = observedAt,
            SourceTimeSeconds = float.IsFinite(values[RunTime]) ? values[RunTime] : null,
            // No native sequence, car/stage IDs, legality verdict or measured wheel geometry in this packet.
            Wheels = new WheelTrackTelemetry[4],
        };
        // Keep all finite original slots, including legacy channels whose runtime population is unverified.
        // Index labels deliberately avoid assigning unsupported meanings to inherited F1-era slots.
        for (int i = 0; i < values.Length; i++)
            if (float.IsFinite(values[i])) result.Channels[RawSlotNames[i]] = values[i];
        int[] sourceWheel = [2, 3, 0, 1]; // Wire RL RR FL FR -> target FL FR RL RR.
        (string Name, int Offset)[] channels = [("suspension_position", SuspRl), ("suspension_velocity", SuspVelRl),
            ("wheel_speed", WheelSpeedRl), ("brake_temperature", BrakeTempRl), ("tyre_pressure", TyrePressRl)];
        for (int wheelIndex = 0; wheelIndex < 4; wheelIndex++)
        {
            var wheel = new WheelTrackTelemetry();
            foreach (var (name, offset) in channels)
            {
                float value = values[offset + sourceWheel[wheelIndex]];
                if (float.IsFinite(value)) wheel.Channels["extradata3." + name] = value;
            }
            result.Wheels[wheelIndex] = wheel;
        }
        return result;
    }

    public static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ProcessNames);

    public void Dispose() => Disconnect();
}
