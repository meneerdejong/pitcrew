using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Leest BeamNG.drive via de PitCrew-koppeling (een eigen UDP-protocol in BeamNG,
/// zie PitCrew.Services/Integrations/BeamNG/pitcrew.lua). BeamNG heeft geen shared memory;
/// de koppeling stuurt 60 keer per seconde een PCB1-pakket naar 127.0.0.1:4580.
///
/// BeamNG kent geen ronden of sessies. Een "rit" begint bij de eerste pakketten en
/// eindigt na twee seconden stilte of bij een ander voertuig of level. Het einde
/// wordt als één frame met GameState.FrontEnd doorgegeven, zodat de app de sessie
/// netjes afsluit zoals bij het verlaten van een AMS2-sessie.
///
/// De sessie heet "Test" (vrij rijden): alles wat rondes nodig heeft - bochten
/// herkennen, delta, rondecoaching - schakelt de app daarop zelf uit.
///
/// Met PCB4 weet de koppeling ook de stand van het spel. Een missie die start of stopt is een
/// laadscherm (FrontEnd): geen rit, geen sessie. Een rallyproef van het spel (missietype rallyStage
/// of rallyLoop) is een proef zoals bij DiRT Rally 2.0: TimeAttack, met de officiele tijd, afstand en
/// lengte van het spel, en de naam van de proef als baan. Een andere missie is een eigen rit.
///
/// Met PCB5 ook een race van het spel met de speler erin (Time Trials): TimeAttack met de ronden en
/// rondetijden van het spel; de rondeafstand telt vanaf het begin van de ronde, en na een hele ronde op
/// een rondcircuit is de lengte bekend. Bij een rallyproef de laatste notitie van de navigator.
/// </summary>
public sealed class BeamNGUdpReader : ITelemetryReader, IProximitySource, IVehicleStateSource, IRallyStageSource,
    IRallyCodriverSource
{
    public string GameName => "BeamNG.drive";

    public const int Port = 4580;
    public static readonly string[] ProcessNames = { "BeamNG.drive.x64", "BeamNG.drive" };

    private const long SilenceMs = 2000;
    // Het level komt via een omweg binnen (mailbox van de game-engine). Zo lang
    // wachten we ermee voordat de rit onder een algemene naam begint.
    private const float LevelGraceSeconds = 3f;
    private const string UnknownLevel = "beamng";

    private readonly Func<bool> _isGameRunning;
    private readonly BeamNGTelemetryMapper _mapper = new();
    private readonly UdpLatestReceiver _receiver = new(Port, BeamNGPacket.Size, "BeamNG");

    private bool _isConnected;
    private TelemetryData? _lastFrame;
    private DriftProximity _proximity = DriftProximity.None;
    private VehicleDamage? _damage;
    private Destruction.StuntFrame? _stunt;
    private float _wheelRadius;
    private uint _rideVehicleId;
    private string _rideLevel = "";
    private string _rideMission = "";
    private BeamNGPacket? _lastPacket;
    // Ronden in een race van het spel: de ritafstand bij het begin van deze ronde, en de lengte van een ronde.
    private uint _lapsSeen;
    private float _lapStartDistance;
    private float _lapLength;

    public BeamNGUdpReader() : this(null) { }

    /// <param name="isGameRunning">Alleen voor tests: vervangt de proces-controle.</param>
    public BeamNGUdpReader(Func<bool>? isGameRunning)
    {
        _isGameRunning = isGameRunning ?? IsGameProcessRunning;
    }

    public bool IsConnected => _isConnected;
    public event EventHandler<bool>? ConnectionChanged;

    /// <summary>Waarom er geen verbinding is (poort bezet), voor een hint in de app.</summary>
    public string? LastConnectError => _receiver.LastError;

    /// <summary>Aantal ontvangen pakketten sinds het openen van de poort.</summary>
    public long PacketsReceived => _receiver.PacketsReceived;

    /// <summary>Versie van de koppeling in BeamNG: 2 meet de omgeving, 1 nog niet.</summary>
    public int ProtocolVersion { get; private set; }

    /// <summary>De ruimte om de auto heen uit het laatste pakket (PCB2).</summary>
    public DriftProximity Proximity => _proximity;

    /// <summary>Schade per onderdeel uit het laatste pakket (PCB3), anders null.</summary>
    public VehicleDamage? Damage => _damage;

    /// <summary>De stand van de auto voor de destructie-telling (PCB3), anders null.</summary>
    public Destruction.StuntFrame? Stunt => _stunt;

    /// <summary>Grootste wielstraal uit het laatste pakket (m).</summary>
    public float WheelRadius => _wheelRadius;

    /// <summary>
    /// Timet het spel nu een proef (een rallymissie, PCB4)? Zo niet, dan timet de rally-telling zelf:
    /// van wegrijden tot stilstaan, zoals voor PCB4.
    /// </summary>
    public bool TimesStages => _lastPacket is { RallyStage: true, ReplayActive: not true };

    /// <summary>BeamNG geeft schade per onderdeel door (PCB3 en later).</summary>
    public bool ReportsDamage => true;

    /// <summary>De lopende missie (PCB4), anders leeg.</summary>
    public string MissionId => _lastPacket?.MissionId ?? "";

    /// <summary>Keren teruggezet op de weg in deze proef (PCB4).</summary>
    public int Recoveries => (int)(_lastPacket?.Recoveries ?? 0);

    /// <summary>De laatste notitie van de navigator (PCB5, rallyproef), anders leeg.</summary>
    public string LastPacenote => _lastPacket is { RallyStage: true, ReplayActive: not true } p ? p.Pacenote : "";

    /// <summary>Een race van het spel met ronden (Time Trials, PCB5), geen rallyproef: de race-HUD.</summary>
    public bool InGameRace => _lastPacket is { InRace: true, RallyStage: false, ReplayActive: not true };

    public bool TryConnect()
    {
        if (!_receiver.EnsureOpen()) return false;
        var (data, age) = _receiver.Latest;
        return data != null && age < SilenceMs;
    }

    public void Disconnect()
    {
        _receiver.Close();
        bool wasConnected = _isConnected;
        _isConnected = false;
        _lastFrame = null;
        ClearVehicleState();
        _mapper.Reset();
        if (wasConnected) ConnectionChanged?.Invoke(this, false);
    }

    public TelemetryData? ReadTelemetry()
    {
        if (!_receiver.IsOpen && (!_isGameRunning() || !_receiver.EnsureOpen()))
            return null;

        var (raw, age) = _receiver.Latest;
        if (raw == null || age >= SilenceMs)
        {
            var end = EndRide();
            if (end == null && !_isGameRunning())
                _receiver.Close(); // spel weg: poort vrijgeven
            return end;
        }

        var packet = BeamNGPacket.TryParse(raw);
        if (packet == null) return _lastFrame;

        // Een missie start of stopt: laadscherm en overvloeier, de auto wordt neergezet. Geen rit;
        // een rit die liep is voorbij. Anders werd het neerzetten een eigen korte sessie met intro.
        if (packet.MissionTransition && packet.ReplayActive != true)
        {
            return _lastFrame != null ? EndRide() : null;
        }

        // Lopen (BeamNG's "Unicycle", uitgestapt) is geen rit: geen sessie, geen Carlo, geen sloop- of driftrun
        // (8 oktober: uitstappen na de monstertruck begon een sloopsessie met "Unicycle").
        if (IsWalking(packet))
            return _lastFrame != null ? EndRide() : null;

        // Ander voertuig, ander level of een andere missie: eerst de lopende rit afsluiten.
        if (_lastFrame != null)
        {
            bool otherVehicle = packet.VehicleId != _rideVehicleId;
            bool otherLevel = packet.Level.Length > 0 && _rideLevel.Length > 0 && packet.Level != _rideLevel;
            bool otherMission = packet.Version >= 4 && packet.MissionId != _rideMission;
            if (otherVehicle || otherLevel || otherMission)
                return EndRide();
        }

        if (!_isConnected)
        {
            _isConnected = true;
            ConnectionChanged?.Invoke(this, true);
        }

        _rideVehicleId = packet.VehicleId;
        _rideMission = packet.MissionId;
        _lastPacket = packet;
        ProtocolVersion = packet.Version;
        _proximity = packet.ToProximity();
        if (packet.Level.Length > 0) _rideLevel = packet.Level;

        var frame = _mapper.Map(packet);
        _damage = packet.ToDamage();
        _wheelRadius = packet.WheelRadius.Max();
        _stunt = _damage == null ? null : new Destruction.StuntFrame(
            packet.SimTime,
            new System.Numerics.Vector3(packet.Position.X, packet.Position.Y, packet.Position.Z),
            new System.Numerics.Vector3(packet.Velocity.X, packet.Velocity.Y, packet.Velocity.Z),
            new System.Numerics.Vector3(packet.Forward.X, packet.Forward.Y, packet.Forward.Z),
            new System.Numerics.Vector3(packet.Up.X, packet.Up.Y, packet.Up.Z),
            packet.WheelContact,
            packet.WheelContactKnown,
            _damage,
            packet.OtherGap >= 0f ? packet.OtherGap : float.NaN,
            frame.LastCollisionMagnitude,
            packet.DamageDealt,
            (int)packet.CarsWrecked);
        if (_rideLevel.Length > 0)
            frame.TrackName = _rideLevel;
        else if (_mapper.RideSeconds >= LevelGraceSeconds)
            frame.TrackName = _rideLevel = UnknownLevel;
        if (packet.InMission && packet.ReplayActive != true)
        {
            // De missie is de baan: een proef heeft zijn eigen beste tijd, niet het hele level.
            frame.TrackName = packet.MissionName.Length > 0 ? packet.MissionName : packet.MissionId;
            frame.TrackVariation = "";
        }
        if (packet.ReplayActive != true)
        {
            if (packet.RallyStage) ApplyStage(frame, packet);
            else if (packet.InRace) ApplyRace(frame, packet);
        }
        ApplyReplay(frame, packet);
        frame.TranslatedTrackName = frame.TrackName;

        _lastFrame = frame;
        return frame;
    }

    /// <summary>Replay status comes from the native GE replay module, never from a stopped or rewound vehicle clock.</summary>
    internal static void ApplyReplay(TelemetryData frame, BeamNGPacket packet)
    {
        bool focusMatches = packet.ReplayFocusVehicleId == packet.VehicleId;
        if (packet.ReplayActive == true)
        {
            frame.GameState = packet.ReplayPaused == true ? GameState.IngamePaused : GameState.IngameReplay;
            // Live mission/race state may outlive the replay segment. Only the replay clip's own observed car is known.
            frame.SessionState = SessionState.Test;
            frame.ViewingOtherCar = !focusMatches;
        }
        frame.Replay = new ReplayTelemetry
        {
            Active = packet.ReplayActive,
            PositionSeconds = packet.ReplayPositionSeconds,
            PlaybackSpeed = packet.ReplayPlaybackSpeed,
            TimelineId = packet.ReplayActive == true ? "beamng-replay:" + packet.ReplaySerial : "",
            FocusId = "beamng-vehicle:" + packet.VehicleId,
            FocusWorldPosition = frame.WorldPosition,
            VehicleTelemetryAvailable = packet.ReplayActive != true || focusMatches,
            // The GFX object supplies position and velocity during playback. Recorded controls and wheel dynamics are
            // not established by this API; current controller inputs must not become a replay driving diagnosis.
            InputsAvailable = packet.ReplayActive == false,
            WheelTelemetryAvailable = packet.ReplayActive == false && packet.WheelContactKnown,
        };
    }

    /// <summary>
    /// Een rallyproef van het spel: de tijd, afstand en lengte zoals het spel ze meet, en uitgereden
    /// als het spel dat zegt. Zo werkt de rally-telling zoals bij DiRT Rally 2.0 en Richard Burns Rally.
    /// </summary>
    internal static void ApplyStage(TelemetryData frame, BeamNGPacket packet)
    {
        frame.SessionState = SessionState.TimeAttack;
        frame.TrackLength = packet.StageLength;
        frame.LapDistance = Math.Min(packet.StageDistance, packet.StageLength);
        frame.CurrentLapTime = packet.StageTime;
        frame.LapsCompleted = packet.StageComplete ? 1 : 0;
        frame.CurrentLap = packet.StageComplete ? 2 : 1;
        frame.LastLapTime = packet.StageComplete ? packet.StageTime : -1f;
    }

    /// <summary>
    /// Een race van het spel (Time Trials): de ronden en tijden van het spel. De afstand in de ronde telt
    /// vanaf het begin van de ronde (de ritafstand van de mapper), en na een hele ronde op een rondcircuit
    /// is de lengte van een ronde bekend.
    /// </summary>
    private void ApplyRace(TelemetryData frame, BeamNGPacket packet)
    {
        float ride = frame.LapDistance;
        if (packet.LapsCompleted < _lapsSeen || ride < _lapStartDistance)
        {
            // Opnieuw gestart.
            _lapStartDistance = ride;
            _lapLength = 0f;
        }
        else if (packet.LapsCompleted > _lapsSeen)
        {
            if (packet.RaceClosed) _lapLength = ride - _lapStartDistance;
            _lapStartDistance = ride;
        }
        _lapsSeen = packet.LapsCompleted;

        frame.SessionState = SessionState.TimeAttack;
        frame.CurrentLapTime = packet.LapTime;
        frame.LastLapTime = packet.LastLapTime > 0f ? packet.LastLapTime : -1f;
        frame.LapsCompleted = (int)packet.LapsCompleted;
        frame.CurrentLap = (int)packet.LapsCompleted + 1;
        frame.LapsInEvent = packet.LapCount;
        frame.LapDistance = Math.Max(0f, ride - _lapStartDistance);
        frame.TrackLength = _lapLength;
    }

    /// <summary>Eén afsluitend frame (FrontEnd) als er een rit liep, anders null.</summary>
    private TelemetryData? EndRide()
    {
        var last = _lastFrame;
        _lastFrame = null;
        _rideLevel = "";
        _rideMission = "";
        _lapsSeen = 0;
        _lapStartDistance = 0f;
        _lapLength = 0f;
        ClearVehicleState();
        _mapper.Reset();
        _lastPacket = null;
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

    private void ClearVehicleState()
    {
        _proximity = DriftProximity.None;
        _damage = null;
        _stunt = null;
        _wheelRadius = 0f;
    }

    private static bool IsWalking(BeamNGPacket p) =>
        string.Equals(p.Model, "unicycle", StringComparison.OrdinalIgnoreCase)
        || string.Equals(p.Vehicle, "unicycle", StringComparison.OrdinalIgnoreCase);

    public static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ProcessNames);

    public void Dispose() => Disconnect();
}

/// <summary>
/// Zet PCB1-pakketten om naar TelemetryData in AMS2-vorm.
///
/// BeamNG geeft wereldvectoren (Z omhoog). PitCrew rekent in de lokale assen van AMS2:
/// +x links, +y omhoog, +z achteruit. Versnelling en gierhoeksnelheid stuurt de
/// koppeling bewust niet mee: de assen en tekens van BeamNG's sensoren zijn niet
/// gedocumenteerd, dus die worden hier afgeleid uit opeenvolgende pakketten, waarvan
/// de betekenis wel vaststaat.
/// </summary>
internal sealed class BeamNGTelemetryMapper
{
    private const float Smoothing = 0.35f;

    private bool _hasPrevious;
    private float _prevSimTime;
    private BeamNGPacket.Vector3 _prevVelocity;
    private float _prevHeading;
    private float _prevDamage;
    private float _rideStartSimTime;
    private float _rideDistance;
    private float[] _accel = new float[3];
    private float _yawRate;

    public float RideSeconds { get; private set; }

    public void Reset()
    {
        _hasPrevious = false;
        _rideDistance = 0;
        _accel = new float[3];
        _yawRate = 0;
        RideSeconds = 0;
    }

    public TelemetryData Map(BeamNGPacket p)
    {
        var forward = Normalize(p.Forward, new(0, 1, 0));
        var up = Normalize(p.Up, new(0, 0, 1));
        var right = forward.Cross(up);
        var v = p.Velocity;

        float heading = MathF.Atan2(forward.X, forward.Y); // naar rechts draaien = groter

        if (!_hasPrevious || p.SimTime < _prevSimTime)
        {
            // Eerste pakket, of het voertuig is gereset (simTime begint opnieuw).
            _rideStartSimTime = _hasPrevious ? _rideStartSimTime - (_prevSimTime - p.SimTime) : p.SimTime;
            _prevSimTime = p.SimTime;
            _prevVelocity = v;
            _prevHeading = heading;
            _prevDamage = p.Damage;
            _hasPrevious = true;
        }

        float dt = p.SimTime - _prevSimTime;
        float collision = 0;
        if (dt is > 0.0001f and < 0.5f)
        {
            var dv = (v - _prevVelocity) * (1f / dt);
            var localAccel = new[] { -dv.Dot(right), dv.Dot(up), -dv.Dot(forward) };
            for (int i = 0; i < 3; i++)
                _accel[i] += (localAccel[i] - _accel[i]) * Smoothing;

            float dHeading = heading - _prevHeading;
            if (dHeading > MathF.PI) dHeading -= 2 * MathF.PI;
            if (dHeading < -MathF.PI) dHeading += 2 * MathF.PI;
            _yawRate += (dHeading / dt - _yawRate) * Smoothing;

            _rideDistance += v.Length * dt;
            collision = Math.Max(0, p.Damage - _prevDamage);
        }
        if (dt > 0)
        {
            _prevSimTime = p.SimTime;
            _prevVelocity = v;
            _prevHeading = heading;
            _prevDamage = p.Damage;
        }
        RideSeconds = Math.Max(0, p.SimTime - _rideStartSimTime);

        var localVelocity = new[] { -v.Dot(right), v.Dot(up), -v.Dot(forward) };
        float forwardSpeed = v.Dot(forward);

        uint flags = 0;
        if (p.EngineRunning) flags |= (uint)CarFlags.EngineActive;
        if (p.AbsActive) flags |= (uint)CarFlags.ABS;
        if (p.TractionControlActive) flags |= (uint)CarFlags.TCS;
        if (p.Handbrake > 0.5f) flags |= (uint)CarFlags.Handbrake;

        var data = new TelemetryData
        {
            Timestamp = DateTime.UtcNow,
            TrackLimits = p.ToTrackLimits(),
            SequenceNumber = p.Sequence,
            GameState = GameState.IngamePlaying,
            SessionState = SessionState.Test,
            RaceState = RaceState.Racing,

            CarName = p.Vehicle.Length > 0 ? p.Vehicle : p.Model,
            CarClass = p.Model,
            Position = 1,
            NumParticipants = 1,
            CurrentLap = 1,
            LapsCompleted = 0,
            LapDistance = _rideDistance,
            CurrentLapTime = RideSeconds,
            LastLapTime = -1f,
            BestLapTime = -1f,
            PersonalBestLapTime = -1f,
            WorldBestLapTime = -1f,
            Sector1Time = -1f,
            Sector2Time = -1f,
            Sector3Time = -1f,

            Throttle = p.Throttle,
            Brake = p.Brake,
            Clutch = p.Clutch,
            Handbrake = p.Handbrake,
            Steering = Math.Clamp(p.Steering, -1f, 1f),

            Speed = v.Length,
            RPM = p.Rpm,
            MaxRPM = p.MaxRpm,
            Gear = p.Gear,
            CarFlags = flags,
            ABSActive = p.AbsActive,
            FuelLevel = Math.Clamp(p.FuelRatio, 0f, 1f),
            FuelCapacity = p.FuelCapacity > 1f ? p.FuelCapacity : 0f,
            WaterTemp = p.WaterTemp,
            OilTemp = p.OilTemp,
            LastCollisionMagnitude = collision,
            LastCollisionIndex = -1,

            LocalVelocity = localVelocity,
            LocalAcceleration = (float[])_accel.Clone(),
            AngularVelocity = new[] { 0f, -_yawRate, 0f }, // AMS2: naar rechts gieren is negatief
            WorldPosition = new[] { p.Position.X, p.Position.Z, -p.Position.Y },
            WorldVelocity = new[] { v.X, v.Z, -v.Y },
            Orientation = new[] { MathF.Asin(Math.Clamp(forward.Z, -1f, 1f)), heading, MathF.Asin(Math.Clamp(right.Z, -1f, 1f)) },
        };

        for (int w = 0; w < 4; w++)
        {
            data.BrakeTemp[w] = p.BrakeTemp[w];
            // AMS2 telt vooruit rollen negatief.
            data.TyreRPS[w] = -MathF.Abs(p.WheelAngularVelocity[w]) * MathF.Sign(forwardSpeed);
        }

        // Grip per wheel from the mod (26 October 2026): the force on the ground (N), and the slip angle from the sideways
        // sliding speed at the contact patch (BeamNG's lastSideSlip, m/s: it comes from getSlipVelEnergy...) against the car's
        // speed. No camber or steering torque in the packet.
        if (p.NativeWheelLoadN.Any(l => l.HasValue)) data.TyreLoad = p.NativeWheelLoadN.Select(l => l ?? 0f).ToArray();
        else if (p.WheelLoad.Any(l => l > 0f)) data.TyreLoad = (float[])p.WheelLoad.Clone();
        if (p.LateralSlipRaw.Any(s => s.HasValue) && MathF.Abs(forwardSpeed) > 5f)
            data.TyreSlipAngle = p.LateralSlipRaw
                .Select(s => s is float side ? MathF.Atan2(side, MathF.Abs(forwardSpeed)) * (180f / MathF.PI) : 0f).ToArray();
        return data;
    }

    private static BeamNGPacket.Vector3 Normalize(BeamNGPacket.Vector3 v, BeamNGPacket.Vector3 fallback)
    {
        float len = v.Length;
        return len > 0.5f ? v * (1f / len) : fallback;
    }
}
