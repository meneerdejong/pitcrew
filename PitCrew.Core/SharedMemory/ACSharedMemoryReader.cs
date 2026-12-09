using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Reads telemetry data from Assetto Corsa Shared Memory
/// AC uses 3 separate memory-mapped files:
///   - Local\acpmf_physics   (580 bytes, ~333Hz)
///   - Local\acpmf_graphics  (288 bytes, ~60Hz)
///   - Local\acpmf_static    (648 bytes, once at session start)
/// All structs use Pack=4 alignment and UTF-16 (wchar_t) strings
/// Offsets verified against mdjarv/assettocorsasharedmemory + Marshal.OffsetOf
/// Maps AC data to PitCrew's TelemetryData model for unified coaching
/// </summary>
public class ACSharedMemoryReader : ITelemetryReader
{
    public string GameName => "Assetto Corsa";
    // Memory mapped file names
    private const string PhysicsMemName = "Local\\acpmf_physics";
    private const int SlipAngleOffset = 656, AligningTorqueOffset = 592;
    private const string GraphicsMemName = "Local\\acpmf_graphics";
    private const string StaticMemName = "Local\\acpmf_static";

    // AC string sizes (wchar_t = 2 bytes per char)
    private const int AC_STRING_MAX = 33;        // char[33] → 66 bytes
    private const int AC_SHORT_STRING_MAX = 15;  // char[15] → 30 bytes (smVersion, acVersion, trackConfig, time strings)

    private MemoryMappedFile? _mmfPhysics;
    private MemoryMappedFile? _mmfGraphics;
    private MemoryMappedFile? _mmfStatic;
    private MemoryMappedViewAccessor? _accPhysics;
    private MemoryMappedViewAccessor? _accGraphics;
    private MemoryMappedViewAccessor? _accStatic;

    private bool _isConnected;
    private readonly object _lock = new();

    // Stale data detection
    // ACC and AC Rally use the same map names with different graphics layouts. Never attach this AC parser to them.
    private static readonly string[] ACProcessNames = { "acs", "acs_x86" };
    private const int StaleFrameThreshold = 40;
    private int _lastPacketId;
    private int _staleFrameCount;

    // Cached static data (only read once per session)
    private string _cachedCarName = "";
    private string _cachedTrackName = "";
    private string _cachedPlayerName = "";
    private string _cachedTrackConfig = "";
    private int _cachedNumCars;
    private float _cachedMaxRpm;
    private float _cachedMaxFuel;
    private float _cachedTrackLength;
    private int _trackLengthRetries;
    private int _cachedNumGears = 6;
    private bool _staticDataRead;

    public bool IsConnected => _isConnected;
    public event EventHandler<bool>? ConnectionChanged;

    public bool TryConnect()
    {
        lock (_lock)
        {
            if (_isConnected) return true;
            if (!IsGameProcessRunning()) return false;

            try
            {
                _mmfPhysics = SharedMemoryMap.OpenRead(PhysicsMemName);
                _mmfGraphics = SharedMemoryMap.OpenRead(GraphicsMemName);
                _mmfStatic = SharedMemoryMap.OpenRead(StaticMemName);

                _accPhysics = _mmfPhysics.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                _accGraphics = _mmfGraphics.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                _accStatic = _mmfStatic.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

                _isConnected = true;
                _staticDataRead = false;
                _trackLengthRetries = 0;
                ConnectionChanged?.Invoke(this, true);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (Exception)
            {
                Disconnect();
                return false;
            }
        }
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            _accPhysics?.Dispose();
            _accGraphics?.Dispose();
            _accStatic?.Dispose();
            _mmfPhysics?.Dispose();
            _mmfGraphics?.Dispose();
            _mmfStatic?.Dispose();

            _accPhysics = null;
            _accGraphics = null;
            _accStatic = null;
            _mmfPhysics = null;
            _mmfGraphics = null;
            _mmfStatic = null;

            _lastPacketId = 0;
            _staleFrameCount = 0;
            _staticDataRead = false;
            _cachedCarName = "";
            _cachedTrackName = "";
            _cachedTrackConfig = "";

            if (_isConnected)
            {
                _isConnected = false;
                ConnectionChanged?.Invoke(this, false);
            }
        }
    }

    public TelemetryData? ReadTelemetry()
    {
        lock (_lock)
        {
            if (!_isConnected || _accPhysics == null)
            {
                if (!IsGameProcessRunning())
                    return null;

                if (!TryConnect())
                    return null;

                _lastPacketId = 0;
                _staleFrameCount = 0;
            }

            try
            {
                SharedMemoryMap.Refresh(_mmfPhysics);
                SharedMemoryMap.Refresh(_mmfGraphics);
                SharedMemoryMap.Refresh(_mmfStatic);
                // Loading a saved replay can change the static pages without destroying the named maps.
                if (_accStatic != null && (ReadWideString(_accStatic, 134, AC_STRING_MAX) != _cachedTrackName
                    || ReadWideString(_accStatic, 68, AC_STRING_MAX) != _cachedCarName)) _staticDataRead = false;
                // Read static data — retry until we get valid data
                // AC fills static memory AFTER circuit is loaded, so it may be empty on first connect
                // The track length can come a moment after the name: asked again for about 10 s (some mod tracks have none).
                if (!_staticDataRead || string.IsNullOrEmpty(_cachedTrackName) || _cachedMaxRpm <= 0
                    || (_cachedTrackLength <= 0 && _trackLengthRetries++ < 600))
                {
                    ReadStaticData();
                    if (!string.IsNullOrEmpty(_cachedTrackName) && _cachedMaxRpm > 0)
                        _staticDataRead = true;
                }

                var data = ReadAllData();

                // Stale data detection using packetId from physics
                int packetId = _accPhysics!.ReadInt32(0); // First field is packetId
                if (packetId == _lastPacketId)
                {
                    _staleFrameCount++;
                    if (_staleFrameCount >= StaleFrameThreshold)
                    {
                        if (!IsGameProcessRunning())
                        {
                            Debug.WriteLine("[AC SharedMemory] Game process gone + stale data → disconnecting");
                            Disconnect();
                            return null;
                        }
                        _staleFrameCount = StaleFrameThreshold / 2;
                    }
                }
                else
                {
                    _staleFrameCount = 0;
                    _lastPacketId = packetId;
                }

                return data;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AC SharedMemory] Read error: {ex.Message}");
                Disconnect();
                return null;
            }
        }
    }

    private static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ACProcessNames);

    /// <summary>
    /// Read static data (car name, track, etc.) - only changes on session start
    /// SPageFileStatic layout with Pack=4 alignment:
    /// - wchar_t[N] = N*2 bytes, NO trailing padding unless next field needs 4-byte align
    /// - Padding rule: if (current_offset % 4 != 0) AND next field is int/float → add 2 bytes
    /// </summary>
    private void ReadStaticData()
    {
        if (_accStatic == null) return;
        var a = _accStatic;
        int offset = 0;

        // SPageFileStatic struct layout (Pack=4, CharSet.Unicode)
        // Offsets verified against official AC shared memory reference + mdjarv C# library

        // smVersion: wchar_t[15] = 30 bytes (next is wchar_t → no padding)
        string smVersion = ReadWideString(a, offset, AC_SHORT_STRING_MAX);
        offset += 30;                                                       // offset = 30
        // acVersion: wchar_t[15] = 30 bytes (next is int, 60%4=0 → no padding)
        string acVersion = ReadWideString(a, offset, AC_SHORT_STRING_MAX);
        offset += 30;                                                       // offset = 60

        Debug.WriteLine($"[AC Static] smVersion='{smVersion}' acVersion='{acVersion}'");

        // numberOfSessions: int
        offset += 4;                                                        // offset = 64
        // numCars: int
        _cachedNumCars = a.ReadInt32(offset); offset += 4;                  // offset = 68

        // carModel: wchar_t[33] = 66 bytes (next is wchar_t → no padding)
        _cachedCarName = ReadWideString(a, offset, AC_STRING_MAX); offset += 66;  // offset = 134
        // track: wchar_t[33] = 66 bytes (next is wchar_t → no padding)
        _cachedTrackName = ReadWideString(a, offset, AC_STRING_MAX); offset += 66; // offset = 200
        // playerName: wchar_t[33] = 66 bytes. Read since 11 November 2026: without it the commentator called the driver by
        // his car ("The ACF GT3 - McLaren 720S GT3 EVO 2023 is on the march"); the ACC reader takes the same two fields.
        string firstName = ReadWideString(a, offset, AC_STRING_MAX);
        offset += 66;                                                       // offset = 266
        // playerSurname: wchar_t[33] = 66 bytes
        string surname = ReadWideString(a, offset, AC_STRING_MAX);
        _cachedPlayerName = (firstName + " " + surname).Trim();
        offset += 66;                                                       // offset = 332
        // playerNick: wchar_t[33] = 66 bytes (next is int, 398%4=2 → +2 padding)
        offset += 66;                                                       // offset = 398
        offset += 2; // Pack=4 padding before sectorCount (int)             // offset = 400

        // sectorCount: int
        offset += 4;                                                        // offset = 404
        // maxTorque: float
        offset += 4;                                                        // offset = 408
        // maxPower: float
        offset += 4;                                                        // offset = 412

        // maxRpm: int in AC docs, but some AC builds may use float
        // Try int first, if out of range try float interpretation
        int rawMaxRpmInt = a.ReadInt32(offset);
        if (rawMaxRpmInt > 0 && rawMaxRpmInt < 20000)
        {
            _cachedMaxRpm = rawMaxRpmInt;
        }
        else
        {
            // Fallback: read same bytes as float (some AC versions/mods)
            float rawMaxRpmFloat = a.ReadSingle(offset);
            _cachedMaxRpm = (rawMaxRpmFloat > 0 && rawMaxRpmFloat < 20000) ? rawMaxRpmFloat : 0;
        }
        offset += 4;                                                        // offset = 416

        // maxFuel: float (tank capacity in liters)
        _cachedMaxFuel = a.ReadSingle(offset); offset += 4;                 // offset = 420

        Debug.WriteLine($"[AC Static] numCars={_cachedNumCars} car='{_cachedCarName}' track='{_cachedTrackName}' maxRpm={_cachedMaxRpm} (rawInt={rawMaxRpmInt}) maxFuel={_cachedMaxFuel}");

        // Also dump first 80 raw bytes for diagnosis if data looks empty
        if (string.IsNullOrEmpty(_cachedTrackName))
        {
            byte[] rawDump = new byte[80];
            _accStatic!.ReadArray(0, rawDump, 0, 80);
            Debug.WriteLine($"[AC Static] RAW FIRST 80 BYTES: {BitConverter.ToString(rawDump)}");
        }

        // suspensionMaxTravel[4]: 4 floats
        offset += 16;                                                       // offset = 436
        // tyreRadius[4]: 4 floats
        offset += 16;                                                       // offset = 452

        // --- v1.5 additions ---
        // maxTurboBoost: float
        offset += 4;                                                        // offset = 456
        // airTemp (Deprecated1): float
        offset += 4;                                                        // offset = 460
        // roadTemp (Deprecated2): float
        offset += 4;                                                        // offset = 464
        // penaltiesEnabled: int (bool in doc, int in practice)
        offset += 4;                                                        // offset = 468
        // aidFuelRate: float
        offset += 4;                                                        // offset = 472
        // aidTireRate: float
        offset += 4;                                                        // offset = 476
        // aidMechanicalDamage: float
        offset += 4;                                                        // offset = 480
        // aidAllowTyreBlankets: int
        offset += 4;                                                        // offset = 484
        // aidStability: float
        offset += 4;                                                        // offset = 488
        // aidAutoClutch: int
        offset += 4;                                                        // offset = 492
        // aidAutoBlip: int
        offset += 4;                                                        // offset = 496

        // --- v1.7.1 additions ---
        // hasDRS: int
        offset += 4;                                                        // offset = 500
        // hasERS: int
        offset += 4;                                                        // offset = 504
        // hasKERS: int
        offset += 4;                                                        // offset = 508
        // kersMaxJ: float
        offset += 4;                                                        // offset = 512
        // engineBrakeSettingsCount: int
        offset += 4;                                                        // offset = 516
        // ersPowerControllerCount: int
        offset += 4;                                                        // offset = 520

        // --- v1.7.2 additions ---
        // trackSPlineLength: float (track length in meters)
        float splineLength = a.ReadSingle(offset);
        _cachedTrackLength = splineLength is > 100f and < 100_000f ? splineLength : 0f;
        offset += 4;                                                        // offset = 524
        // trackConfiguration: wchar_t[15] = 30 bytes (next is float, 554%4=2 → +2 padding)
        _cachedTrackConfig = ReadWideString(a, offset, AC_SHORT_STRING_MAX);
        offset += 30;                                                       // offset = 554
        offset += 2; // Pack=4 padding before ersMaxJ                       // offset = 556

        // --- v1.10.2 additions ---
        // ersMaxJ: float
        offset += 4;                                                        // offset = 560

        // --- v1.13 additions ---
        // isTimedRace: int
        offset += 4;                                                        // offset = 564
        // hasExtraLap: int
        offset += 4;                                                        // offset = 568
        // carSkin: wchar_t[33] = 66 bytes (next is int, 634%4=2 → +2 padding)
        offset += 66;                                                       // offset = 634
        offset += 2; // Pack=4 padding                                      // offset = 636
        // reversedGridPositions: int
        offset += 4;                                                        // offset = 640
        // pitWindowStart: int
        offset += 4;                                                        // offset = 644
        // pitWindowEnd: int
        offset += 4;                                                        // offset = 648

        _cachedNumGears = 6; // Default, AC doesn't expose this in static struct
    }

    /// <summary>
    /// Read all AC shared memory regions and map to TelemetryData
    /// </summary>
    private TelemetryData ReadAllData()
    {
        var physics = ReadPhysics();
        var graphics = ReadGraphics(); // Must be after physics — sets _lastCarCoordinates

        return new TelemetryData
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = (uint)(graphics.Status == AC_STATUS_REPLAY ? graphics.PacketId : physics.PacketId),
            Replay = new ReplayTelemetry
            {
                Active = graphics.Status == AC_STATUS_PAUSE ? null : graphics.Status == AC_STATUS_REPLAY,
                PlaybackSpeed = float.IsFinite(graphics.ReplayMultiplier) && graphics.ReplayMultiplier is >= 0 and <= 64
                    ? graphics.ReplayMultiplier : null,
                FocusWorldPosition = _lastCarCoordinates.All(float.IsFinite) ? (float[])_lastCarCoordinates.Clone() : null,
                // AC shared memory does not identify the replay camera car. Its player physics cannot be joined to it.
                VehicleTelemetryAvailable = false,
                InputsAvailable = false,
                WheelTelemetryAvailable = false,
            },

            // Game State — map AC status to AMS2 enums
            GameState = MapACStatus(graphics.Status),
            SessionState = MapACSessionType(graphics.Session),
            RaceState = graphics.Status is AC_STATUS_LIVE or AC_STATUS_REPLAY ? RaceState.Racing : RaceState.NotStarted,

            // Track & Car
            TrackName = _cachedTrackName,
            TrackVariation = _cachedTrackConfig,
            CarName = _cachedCarName,
            // The names AC shows (ui_car.json, ui_track.json), for what the coaches say; the folder names stay the keys
            CarDisplayName = AcContentNames.Car(_cachedCarName) ?? "",
            TranslatedTrackName = AcContentNames.Track(_cachedTrackName, _cachedTrackConfig) ?? "",
            TranslatedTrackVariation = AcContentNames.Track(_cachedTrackName, _cachedTrackConfig) ?? "",
            CarClass = "", // AC doesn't provide class in shared memory

            // Position & Lap
            Position = graphics.Position,
            NumParticipants = _cachedNumCars,
            CurrentLap = graphics.CompletedLaps + 1,
            LapsCompleted = graphics.CompletedLaps,
            // Only for a race: what the field holds in practice is not known. A sane number of laps or nothing.
            LapsInEvent = MapACSessionType(graphics.Session) == SessionState.Race && graphics.NumberOfLaps is > 0 and < 1000
                ? (uint)graphics.NumberOfLaps : 0,
            // Metres along the lap, like AMS2 and LMU. The 0..1 position with no track length made Jack's lap charts blocky,
            // left AC out of the distance driven and switched the corner coach off (28 September).
            LapDistance = _cachedTrackLength > 0 ? graphics.NormalizedCarPosition * _cachedTrackLength : graphics.NormalizedCarPosition,
            // Kunos' world is the mirror image of AMS2's: a lap of Monza (clockwise) turns +360 degrees here and -360 in
            // RaceRoom at Zandvoort (also clockwise), measured from the recorded positions on 26 October 2026, as ACC and EVO
            WorldMirrored = true,
            TrackLength = _cachedTrackLength,
            CurrentSector = graphics.CurrentSectorIndex,
            LapInvalidated = false, // AC doesn't expose isValidLap in shared memory
            PlayerName = _cachedPlayerName,

            // Timing
            CurrentLapTime = graphics.iCurrentTime / 1000f,
            LastLapTime = graphics.iLastTime / 1000f,
            BestLapTime = graphics.iBestTime / 1000f,
            PersonalBestLapTime = graphics.iBestTime / 1000f,
            Sector1Time = graphics.LastSectorTime / 1000f,

            // Inputs
            Throttle = physics.Gas,
            Brake = physics.Brake,
            Steering = physics.SteerAngle,
            Clutch = 1.0f - physics.Clutch, // AC: 0=engaged, 1=disengaged → invert for PitCrew
            Handbrake = 0,

            // Car State
            Speed = physics.SpeedKmh / 3.6f, // Convert km/h to m/s for consistency
            RPM = physics.Rpms,
            MaxRPM = _cachedMaxRpm,
            Gear = physics.Gear - 1, // AC: 0=R, 1=N, 2+=forward → PitCrew: -1=R, 0=N, 1+=forward
            NumGears = _cachedNumGears,
            ABSActive = physics.Abs > 0,

            // Fuel — AC fuel is absolute liters, convert to fraction for PitCrew
            FuelLevel = _cachedMaxFuel > 0 ? physics.Fuel / _cachedMaxFuel : physics.Fuel,
            FuelCapacity = _cachedMaxFuel,
            BrakeBias = physics.BrakeBias,

            // Tyres (FL, FR, RL, RR)
            TyreTemp = physics.TyreCoreTemperature,
            TyreTempLeft = TreadZone(physics, left: true),
            TyreTempCenter = TreadZone(physics, left: null),
            TyreTempRight = TreadZone(physics, left: false),
            TyreWear = TyreWearScale.FromAcGrip(physics.TyreWear), // AC gives the grip left (100 = new): see TyreWearScale
            TyrePressure = physics.WheelsPressure,
            BrakeTemp = physics.BrakeTemp,
            BrakeDamage = new float[4],
            SuspensionDamage = new float[4], // AC: from damage struct
            SuspensionTravel = physics.SuspensionTravel,
            // Grip per wheel (26 October 2026, for Carlo's camber advice later): the GripChannels line in sync.log says what AC fills
            TyreSlipAngle = physics.SlipAngle,
            TyreLoad = physics.WheelLoad,
            TyreCamber = physics.CamberRad?.Select(r => r * (180f / MathF.PI)).ToArray(),
            TyreAligningTorque = physics.AligningTorque,
            RideHeight = physics.RideHeight,
            TyreRPS = physics.WheelAngularSpeed,

            // Motion & Physics
            // AMS2 axes: +x left, +y up, +z backwards, in m/s and m/s². AC's localVelocity[2] and accG[2] are
            // positive forward and accG is in G. Measured on the local AC sessions (Vallelunga, Magione, both
            // clockwise): the integral of accG[0]·9.81/v is −360° per lap, so accG[0] is positive to the left;
            // accG[2] follows the change in speed (r = 0.95); localVelocity[2] ≈ +speed. Same as AcrSharedMemoryReader.
            LocalVelocity = new[] { physics.LocalVelocity[0], physics.LocalVelocity[1], -physics.LocalVelocity[2] },
            // The yaw rate is [1]; which way is positive the balance detector learns per game from normal cornering.
            AngularVelocity = physics.LocalAngularVelocity is { Length: 3 } spin && spin.All(float.IsFinite) ? spin : new float[3],
            SteeringForceRaw = physics.SteeringForceRaw,
            LocalAcceleration = new[] { physics.AccG[0] * 9.81f, physics.AccG[1] * 9.81f, -physics.AccG[2] * 9.81f },
            WorldPosition = _lastCarCoordinates,
            // The way the car travels over the ground, in the world's own axes: the spotter takes its heading from it, and
            // without it knows no left from right (it was never filled here, 11 November 2026).
            WorldVelocity = physics.Velocity is { Length: 3 } travel && travel.All(float.IsFinite) ? travel : new float[3],
            Orientation = new float[] { physics.Heading, physics.Pitch, physics.Roll },

            // Temperatures
            AmbientTemp = physics.AirTemp,
            TrackTemp = physics.RoadTemp,

            // Damage
            AeroDamage = physics.CarDamage.Length > 4 ? physics.CarDamage[4] : 0, // Front
            EngineDamage = 0, // Not directly available
            CrashState = 0,
            TyresOut = physics.TyresOut,
            // AC's penalty flag is the cut warning (slow down to clear it): the track limits flag. Its white flag is left
            // out: AC does not say whether it means a slow car or the last lap.
            HighestFlag = graphics.Flag switch
            {
                1 => FlagColour.Blue,
                2 => FlagColour.Yellow,
                3 => FlagColour.Black,
                5 => FlagColour.Chequered,
                6 => FlagColour.BlackAndWhite,
                _ => FlagColour.None,
            },

            // Pit — use Graphics.IsInPit for better detection, PitLimiter as fallback
            PitMode = graphics.IsInPit ? PitMode.InPit :
                      physics.PitLimiterOn ? PitMode.DrivingIntoPits : PitMode.None,

            // DRS & ERS (AC supports these)
            DrsState = physics.DrsEnabled ? DrsState.Active : DrsState.None,
            ErsDeploymentMode = (ErsDeploymentMode)physics.ErsDeploymentMode,

            // Weather
            RainDensity = 0, // Original AC doesn't have rain
            WindSpeed = 0,

            // Participants — AC doesn't expose other cars via shared memory
            Participants = Array.Empty<ParticipantData>()
        };
    }

    /// <summary>
    /// One tread zone of each tyre, the way AMS2 gives them: left and right as seen from the car (the HUD and Carlo's
    /// camber and pressure checks read them that way). AC gives inner and outer, so on the left wheels (FL, RL) the left
    /// zone is the outer one and on the right wheels the inner one. A version of AC without tread temperatures (zeros)
    /// keeps the core temperature in every zone, as before.
    /// </summary>
    private static float[] TreadZone(ACPhysicsData p, bool? left)
    {
        var zone = new float[4];
        for (int i = 0; i < 4; i++)
        {
            bool leftWheel = i is 0 or 2;
            float[]? source = left switch
            {
                null => p.TyreTempM,
                true => leftWheel ? p.TyreTempO : p.TyreTempI,
                false => leftWheel ? p.TyreTempI : p.TyreTempO,
            };
            float tread = source != null && source.Length > i ? source[i] : 0f;
            zone[i] = tread > 1f ? tread : p.TyreCoreTemperature is { } core && core.Length > i ? core[i] : 0f;
        }
        return zone;
    }

    #region AC Physics Reading

    private ACPhysicsData ReadPhysics()
    {
        var a = _accPhysics!;
        int o = 0;

        var data = new ACPhysicsData();
        data.PacketId = a.ReadInt32(o); o += 4;
        data.Gas = a.ReadSingle(o); o += 4;
        data.Brake = a.ReadSingle(o); o += 4;
        data.Fuel = a.ReadSingle(o); o += 4;
        data.Gear = a.ReadInt32(o); o += 4;
        data.Rpms = a.ReadInt32(o); o += 4;
        data.SteerAngle = a.ReadSingle(o); o += 4;
        data.SpeedKmh = a.ReadSingle(o); o += 4;

        // velocity[3]: in world axes (localVelocity, further on, is in the car's)
        data.Velocity = ReadFloatArray(a, o, 3); o += 12;
        // accG[3]
        data.AccG = ReadFloatArray(a, o, 3); o += 12;

        // wheelSlip[4]
        o += 16; // skip
        // wheelLoad[4] (N; not filled in old versions, but still in memory)
        data.WheelLoad = ReadFloatArray(a, o, 4); o += 16;
        // wheelsPressure[4]
        data.WheelsPressure = ReadFloatArray(a, o, 4); o += 16;
        // wheelAngularSpeed[4]
        data.WheelAngularSpeed = ReadFloatArray(a, o, 4); o += 16;
        // tyreWear[4]
        data.TyreWear = ReadFloatArray(a, o, 4); o += 16;
        // tyreDirtyLevel[4]
        o += 16; // skip
        // tyreCoreTemperature[4]
        data.TyreCoreTemperature = ReadFloatArray(a, o, 4); o += 16;
        // tyreCamberRad[4]
        data.CamberRad = ReadFloatArray(a, o, 4); o += 16;
        // suspensionTravel[4]
        data.SuspensionTravel = ReadFloatArray(a, o, 4); o += 16;

        // drs
        data.DrsEnabled = a.ReadSingle(o) > 0; o += 4;
        // tc
        o += 4; // skip
        // heading
        data.Heading = a.ReadSingle(o); o += 4;
        // pitch
        data.Pitch = a.ReadSingle(o); o += 4;
        // roll
        data.Roll = a.ReadSingle(o); o += 4;

        // cgHeight (skip)
        o += 4;

        // carDamage[5] (front, rear, left, right, ???)
        data.CarDamage = ReadFloatArray(a, o, 5); o += 20;

        // numberOfTyresOut: tyres off the track surface (AC gives no surface per wheel)
        data.TyresOut = a.ReadInt32(o); o += 4;
        // pitLimiterOn
        data.PitLimiterOn = a.ReadInt32(o) > 0; o += 4;
        // abs
        data.Abs = a.ReadSingle(o); o += 4;

        // Skip kersCharge, kersInput
        o += 4; // kersCharge
        o += 4; // kersInput

        // autoShifterOn
        o += 4;
        // rideHeight[2] (front, rear), in metres: in cm like AMS2 and the database (the recorded AC sessions ran 0.068..0.325, so
        // every frame looked bottomed out to the cm checks: BottomingWatch, Carlo's stint data, the offline report).
        data.RideHeight = new float[4];
        float rideHeightFront = a.ReadSingle(o) * 100f; o += 4;
        float rideHeightRear = a.ReadSingle(o) * 100f; o += 4;
        data.RideHeight[0] = rideHeightFront;
        data.RideHeight[1] = rideHeightFront;
        data.RideHeight[2] = rideHeightRear;
        data.RideHeight[3] = rideHeightRear;

        // turboBoost
        data.TurboBoost = a.ReadSingle(o); o += 4;
        // ballast
        o += 4;
        // airDensity (NOT airTemp — airTemp is since 1.6, further down)
        o += 4;

        // since 1.6
        data.AirTemp = a.ReadSingle(o); o += 4;  // airTemp
        data.RoadTemp = a.ReadSingle(o); o += 4;  // roadTemp

        // localAngularVel[3] (rad/s, the car's own axes: [1] is the yaw rate). Skipped until 10 November 2026, so Jack's
        // over- and understeer and Carlo's countersteer count never saw the car rotate in AC (BalanceDetector, StintData).
        data.LocalAngularVelocity = ReadFloatArray(a, o, 3); o += 12;
        // finalFF: the force feedback signal, scale unproven (TelemetryData.SteeringForceRaw)
        data.SteeringForceRaw = a.ReadSingle(o); o += 4;
        // performanceMeter
        o += 4; // skip
        // engineBrake, ersRecoveryLevel
        o += 4; // engineBrake
        o += 4; // ersRecoveryLevel
        // ersPowerLevel
        data.ErsDeploymentMode = a.ReadInt32(o); o += 4;
        // ersHeatCharging, ersIsCharging
        o += 4; // ersHeatCharging
        o += 4; // ersIsCharging
        // kersCurrentKJ
        o += 4;
        // drsAvailable, drsEnabled
        o += 4; // drsAvailable
        o += 4; // drsEnabled (separate from the drs float)

        // brakeTemp[4]
        data.BrakeTemp = ReadFloatArray(a, o, 4); o += 16;

        // clutch
        data.Clutch = a.ReadSingle(o); o += 4;

        // tyreTempI/M/O[4] — tread temperatures inner/middle/outer (°C), as AMS2's three zones
        data.TyreTempI = ReadFloatArray(a, o, 4); o += 16;
        data.TyreTempM = ReadFloatArray(a, o, 4); o += 16;
        data.TyreTempO = ReadFloatArray(a, o, 4); o += 16;

        // since 1.10.2
        o += 4; // isAIControlled

        // since 1.11
        // tyreContactPoint[4]: 4 × Coordinates(3 floats) = 48 bytes
        o += 48;
        // tyreContactNormal[4]: 48 bytes
        o += 48;
        // tyreContactHeading[4]: 48 bytes
        o += 48;
        // brakeBias: float
        data.BrakeBias = a.ReadSingle(o); o += 4;

        // since 1.12
        // localVelocity[3] — more accurate than velocity[] above
        data.LocalVelocity = ReadFloatArray(a, o, 3); o += 12;

        // since 1.14: P2PActivations, P2PStatus, currentMaxRpm, mz[4], fx[4], fy[4], slipRatio[4], then slipAngle[4] at 656
        if (a.Capacity >= SlipAngleOffset + 16) data.SlipAngle = ReadFloatArray(a, SlipAngleOffset, 4);
        // mz[4]: the self-aligning torque per wheel, what the force feedback is made of
        if (a.Capacity >= AligningTorqueOffset + 16) data.AligningTorque = ReadFloatArray(a, AligningTorqueOffset, 4);

        return data;
    }

    #endregion

    #region AC Graphics Reading

    private ACGraphicsData ReadGraphics()
    {
        var a = _accGraphics!;
        int o = 0;

        var data = new ACGraphicsData();
        data.PacketId = a.ReadInt32(o); o += 4;
        data.Status = a.ReadInt32(o); o += 4;
        data.Session = a.ReadInt32(o); o += 4;

        // currentTime: wchar_t[15] = 30 bytes (display string, skip)
        o += 30;
        // lastTime: wchar_t[15]
        o += 30;
        // bestTime: wchar_t[15]
        o += 30;
        // split: wchar_t[15]
        o += 30;

        // completedLaps: int
        data.CompletedLaps = a.ReadInt32(o); o += 4;
        // position: int
        data.Position = a.ReadInt32(o); o += 4;

        // iCurrentTime: int (ms)
        data.iCurrentTime = a.ReadInt32(o); o += 4;
        // iLastTime: int (ms)
        data.iLastTime = a.ReadInt32(o); o += 4;
        // iBestTime: int (ms)
        data.iBestTime = a.ReadInt32(o); o += 4;

        // sessionTimeLeft: float
        o += 4;
        // distanceTraveled: float
        o += 4;

        // isInPit: int
        data.IsInPit = a.ReadInt32(o) > 0; o += 4;

        // currentSectorIndex: int
        data.CurrentSectorIndex = a.ReadInt32(o); o += 4;
        // lastSectorTime: int (ms)
        data.LastSectorTime = a.ReadInt32(o); o += 4;
        // numberOfLaps: int (the race's laps; Carlo had no race length in Assetto Corsa and never gave a fuel plan)
        data.NumberOfLaps = a.ReadInt32(o); o += 4;

        // tyreCompound: wchar_t[33] = 66 bytes (next is float, +2 padding)
        o += 66;  // tyreCompound data
        o += 2;   // Pack=4 padding (242%4=2 → align to 244)

        // replayTimeMultiplier: float
        data.ReplayMultiplier = a.ReadSingle(o); o += 4;
        // normalizedCarPosition: float
        data.NormalizedCarPosition = a.ReadSingle(o); o += 4;

        // carCoordinates[3]: 3 floats
        float cx = a.ReadSingle(o); o += 4;
        float cy = a.ReadSingle(o); o += 4;
        float cz = a.ReadSingle(o); o += 4;

        // Store car coordinates for TelemetryData
        _lastCarCoordinates = new float[] { cx, cy, cz };

        // penaltyTime: float
        o += 4;
        // flag: int (AC_FLAG_TYPE: 0 none, 1 blue, 2 yellow, 3 black, 4 white, 5 chequered, 6 penalty)
        data.Flag = a.ReadInt32(o); o += 4;
        // idealLineOn: int
        o += 4;
        // isInPitLane: int
        o += 4;

        // surfaceGrip: float
        o += 4;

        // since 1.13: mandatoryPitDone: int
        // Note: AC does NOT have isValidLap in Graphics struct
        o += 4; // skip mandatoryPitDone

        return data;
    }

    private float[] _lastCarCoordinates = new float[3];

    #endregion

    #region AC Status Mapping

    // AC status constants
    private const int AC_STATUS_OFF = 0;
    private const int AC_STATUS_REPLAY = 1;
    private const int AC_STATUS_LIVE = 2;
    private const int AC_STATUS_PAUSE = 3;

    // AC session type constants
    private const int AC_SESSION_PRACTICE = 0;
    private const int AC_SESSION_QUALIFY = 1;
    private const int AC_SESSION_RACE = 2;
    private const int AC_SESSION_HOTLAP = 3;
    private const int AC_SESSION_TIME_ATTACK = 4;
    private const int AC_SESSION_DRIFT = 5;
    private const int AC_SESSION_DRAG = 6;

    private static GameState MapACStatus(int acStatus) => acStatus switch
    {
        AC_STATUS_OFF => GameState.FrontEnd,
        AC_STATUS_REPLAY => GameState.IngameReplay,
        AC_STATUS_LIVE => GameState.IngamePlaying,
        AC_STATUS_PAUSE => GameState.IngamePaused,
        _ => GameState.Exited
    };

    private static SessionState MapACSessionType(int acSession) => acSession switch
    {
        AC_SESSION_PRACTICE => SessionState.Practice,
        AC_SESSION_QUALIFY => SessionState.Qualify,
        AC_SESSION_RACE => SessionState.Race,
        AC_SESSION_HOTLAP => SessionState.TimeAttack,
        AC_SESSION_TIME_ATTACK => SessionState.TimeAttack,
        _ => SessionState.Practice
    };

    #endregion

    #region Helpers

    /// <summary>
    /// Read a UTF-16 (wchar_t) string from shared memory
    /// AC uses wchar_t strings, each character is 2 bytes
    /// </summary>
    private static string ReadWideString(MemoryMappedViewAccessor accessor, int offset, int maxChars)
    {
        byte[] bytes = new byte[maxChars * 2];
        accessor.ReadArray(offset, bytes, 0, maxChars * 2);

        // Find null terminator (2-byte)
        int length = 0;
        for (int i = 0; i < maxChars; i++)
        {
            if (bytes[i * 2] == 0 && bytes[i * 2 + 1] == 0)
                break;
            length++;
        }

        return Encoding.Unicode.GetString(bytes, 0, length * 2);
    }

    private static float[] ReadFloatArray(MemoryMappedViewAccessor accessor, int offset, int count)
    {
        float[] result = new float[count];
        for (int i = 0; i < count; i++)
            result[i] = accessor.ReadSingle(offset + (i * 4));
        return result;
    }

    #endregion

    #region Internal Data Structures

    private struct ACPhysicsData
    {
        public int PacketId;
        public float Gas;
        public float Brake;
        public float Fuel;
        public int Gear;
        public int Rpms;
        public float SteerAngle;
        public float SpeedKmh;
        public float[] LocalVelocity;
        public float[]? Velocity;               // m/s in world axes
        public float[]? LocalAngularVelocity;   // rad/s, [1] the yaw rate
        public float SteeringForceRaw;   // finalFF, scale unproven
        public float[] AccG;
        public float[] WheelsPressure;
        public float[] WheelAngularSpeed;
        public float[] TyreWear;
        public float[] TyreCoreTemperature;
        public float[] TyreTempI, TyreTempM, TyreTempO;   // tread surface: inner, middle, outer
        public float[]? WheelLoad, CamberRad, SlipAngle, AligningTorque;
        public float[] SuspensionTravel;
        public bool DrsEnabled;
        public float Heading;
        public float Pitch;
        public float Roll;
        public float[] CarDamage;
        public int TyresOut;
        public bool PitLimiterOn;
        public float Abs;
        public float[] RideHeight;
        public float TurboBoost;
        public float AirTemp;
        public float RoadTemp;
        public int ErsDeploymentMode;
        public float[] BrakeTemp;
        public float Clutch;
        public float BrakeBias;
    }

    private struct ACGraphicsData
    {
        public int PacketId;
        public int Status;
        public int Session;
        public int CompletedLaps;
        public int Position;
        public int iCurrentTime;
        public int iLastTime;
        public int iBestTime;
        public bool IsInPit;
        public int CurrentSectorIndex;
        public int LastSectorTime;
        public float NormalizedCarPosition;
        public int Flag;
        public int NumberOfLaps;
        public float ReplayMultiplier;
    }

    #endregion

    public void Dispose()
    {
        Disconnect();
        GC.SuppressFinalize(this);
    }
}
