using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Reads telemetry data from AMS2/PC2 Shared Memory
/// Uses offset-based reading to match SharedMemory.h version 14 exactly
/// Reads ALL available data including participant info, motion, DRS/ERS, weather
/// </summary>
public class AMS2SharedMemoryReader : ITelemetryReader
{
    public string GameName => "Automobilista 2";
    private const string SharedMemoryName = "$pcars2$";
    
    // Struct sizes and offsets calculated from SharedMemory.h
    private const int STRING_LENGTH_MAX = 64;
    private const int STORED_PARTICIPANTS_MAX = 64;
    private const int TYRE_MAX = 4;
    private const int VEC_MAX = 3;
    private const int TYRE_COMPOUND_NAME_LENGTH_MAX = 40;
    private const int PARTICIPANT_INFO_SIZE = 100;

    /// <summary>
    /// Waar mName in sParticipantInfo begint.
    ///
    /// mIsActive is een bool van één byte en char heeft geen uitlijning nodig,
    /// dus de naam staat op 1 - niet op 4. Met 4 verdwenen de eerste drie
    /// letters van elke naam: "Jasper Hoogendoorn" kwam binnen als "per
    /// Hoogendoorn". Daardoor kon het kampioenschap geen enkele coureur
    /// terugvinden, en noemde de coach ze ook verkeerd.
    ///
    /// De rest van de struct klopt wel: mName[64] loopt tot en met 64, daarna
    /// vult het uit naar 68 voor mWorldPosition, en het geheel is 100 lang.
    /// </summary>
    private const int PARTICIPANT_NAME_OFFSET = 1;
    
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private bool _isConnected;
    private readonly object _lock = new();
    
    // Game process & stale data detection
    private static readonly string[] AMS2ProcessNames = { "AMS2AVX", "AMS2" };
    private const int StaleFrameThreshold = 40; // ~2 seconds at 20Hz polling
    private uint _lastSequenceNumber;
    private int _staleFrameCount;

    // Local player identification for online sessions
    // viewedParticipantIndex can point to other players in online mode,
    // so we cache the local player name and search for it each frame.
    private string? _localPlayerName;

    public bool IsConnected => _isConnected;
    public event EventHandler<bool>? ConnectionChanged;

    public bool TryConnect()
    {
        lock (_lock)
        {
            if (_isConnected) return true;
            
            try
            {
                _mmf = SharedMemoryMap.OpenRead(SharedMemoryName);
                _accessor = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                
                _isConnected = true;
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
            _accessor?.Dispose();
            _mmf?.Dispose();
            _accessor = null;
            _mmf = null;
            _lastSequenceNumber = 0;
            _staleFrameCount = 0;
            _localPlayerName = null;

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
            if (!_isConnected || _accessor == null)
            {
                // Only try to connect if the game process is actually running
                if (!IsGameProcessRunning())
                    return null;
                    
                if (!TryConnect())
                    return null;
                    
                // Reset stale detection on fresh connect
                _lastSequenceNumber = 0;
                _staleFrameCount = 0;
            }
            
            try
            {
                SharedMemoryMap.Refresh(_mmf);
                var data = ReadAllData(_accessor!);
                
                // Stale data detection: if sequence number doesn't change, data is stale
                if (data.SequenceNumber == _lastSequenceNumber)
                {
                    _staleFrameCount++;
                    if (_staleFrameCount >= StaleFrameThreshold)
                    {
                        // Double check: is the game process still running?
                        if (!IsGameProcessRunning())
                        {
                            System.Diagnostics.Debug.WriteLine("[SharedMemory] Game process gone + stale data → disconnecting");
                            Disconnect();
                            return null;
                        }
                        // Process still running but data frozen (e.g. loading screen) - reset counter
                        _staleFrameCount = StaleFrameThreshold / 2;
                    }
                }
                else
                {
                    _staleFrameCount = 0;
                    _lastSequenceNumber = data.SequenceNumber;
                }
                
                return data;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SharedMemory read error: {ex.Message}");
                Disconnect();
                return null;
            }
        }
    }

    /// <summary>
    /// Check if AMS2 game process is running
    /// </summary>
    private static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(AMS2ProcessNames);

    private TelemetryData ReadAllData(MemoryMappedViewAccessor a)
    {
        int offset = 0;
        
        // ===== Version (offset 0) =====
        uint version = a.ReadUInt32(offset); offset += 4;
        uint buildVersion = a.ReadUInt32(offset); offset += 4;
        
        // ===== Game States (offset 8) =====
        uint gameState = a.ReadUInt32(offset); offset += 4;
        uint sessionState = a.ReadUInt32(offset); offset += 4;
        uint raceState = a.ReadUInt32(offset); offset += 4;
        
        // ===== Participant Info (offset 20) =====
        int viewedParticipantIndex = a.ReadInt32(offset); offset += 4;
        int numParticipants = a.ReadInt32(offset); offset += 4;
        
        int viewedIdx = Math.Clamp(viewedParticipantIndex, 0, STORED_PARTICIPANTS_MAX - 1);
        int participantBaseOffset = 28;

        // ── Local player detection (online-safe) ──
        // In offline mode, viewedParticipantIndex is always the local player.
        // In online mode, it can change to other participants (camera switches,
        // server resyncs, spectator mode). We cache the player name on first
        // valid frame and search for it every frame to find the real local player.
        int playerIdx = viewedIdx;

        // First: read the viewed participant's name to seed our cache
        string viewedName = ReadString(a, participantBaseOffset + (viewedIdx * PARTICIPANT_INFO_SIZE) + PARTICIPANT_NAME_OFFSET, STRING_LENGTH_MAX);
        if (_localPlayerName == null && !string.IsNullOrEmpty(viewedName))
        {
            _localPlayerName = viewedName;
        }

        // If we know the local player's name, find them in the participant array
        if (_localPlayerName != null)
        {
            int actualCount = Math.Clamp(numParticipants, 0, STORED_PARTICIPANTS_MAX);
            for (int i = 0; i < actualCount; i++)
            {
                int searchOff = participantBaseOffset + (i * PARTICIPANT_INFO_SIZE);
                bool isActive = a.ReadByte(searchOff) != 0;
                if (!isActive) continue;
                string name = ReadString(a, searchOff + PARTICIPANT_NAME_OFFSET, STRING_LENGTH_MAX);
                if (name == _localPlayerName)
                {
                    playerIdx = i;
                    break;
                }
            }
        }

        // Read local player's participant data
        int pOff = participantBaseOffset + (playerIdx * PARTICIPANT_INFO_SIZE);
        bool playerIsActive = a.ReadByte(pOff) != 0;
        string playerName = ReadString(a, pOff + PARTICIPANT_NAME_OFFSET, STRING_LENGTH_MAX);
        float playerPosX = a.ReadSingle(pOff + 68);
        float playerPosY = a.ReadSingle(pOff + 72);
        float playerPosZ = a.ReadSingle(pOff + 76);
        float currentLapDistance = a.ReadSingle(pOff + 80);
        uint racePosition = a.ReadUInt32(pOff + 84);
        uint lapsCompleted = a.ReadUInt32(pOff + 88);
        uint currentLap = a.ReadUInt32(pOff + 92);
        int currentSector = a.ReadInt32(pOff + 96);
        
        // Read ALL participants for Fred (opponent awareness)
        int actualParticipants = Math.Clamp(numParticipants, 0, STORED_PARTICIPANTS_MAX);
        var participants = new ParticipantData[actualParticipants];
        for (int i = 0; i < actualParticipants; i++)
        {
            int po = participantBaseOffset + (i * PARTICIPANT_INFO_SIZE);
            participants[i] = new ParticipantData
            {
                IsActive = a.ReadByte(po) != 0,
                // Without the "(AI)" AMS2 puts after computer drivers online: the coaches say the name (DriverNames.Clean)
                Name = PitCrewSharp.Core.Coaching.DriverNames.Clean(ReadString(a, po + PARTICIPANT_NAME_OFFSET, STRING_LENGTH_MAX)),
                WorldPosition = new float[]
                {
                    a.ReadSingle(po + 68),
                    a.ReadSingle(po + 72),
                    a.ReadSingle(po + 76)
                },
                CurrentLapDistance = a.ReadSingle(po + 80),
                RacePosition = (int)a.ReadUInt32(po + 84),
                LapsCompleted = (int)a.ReadUInt32(po + 88),
                CurrentLap = (int)a.ReadUInt32(po + 92),
                CurrentSector = a.ReadInt32(po + 96)
            };
        }
        
        // After all 64 participants (offset 28 + 64*100 = 6428)
        offset = participantBaseOffset + (STORED_PARTICIPANTS_MAX * PARTICIPANT_INFO_SIZE);
        
        // ===== Unfiltered Input (offset 6428) =====
        float unfilteredThrottle = a.ReadSingle(offset); offset += 4;
        float unfilteredBrake = a.ReadSingle(offset); offset += 4;
        float unfilteredSteering = a.ReadSingle(offset); offset += 4;
        float unfilteredClutch = a.ReadSingle(offset); offset += 4;
        
        // ===== Vehicle information (offset 6444) =====
        string carName = ReadString(a, offset, STRING_LENGTH_MAX); offset += STRING_LENGTH_MAX;
        string carClassName = ReadString(a, offset, STRING_LENGTH_MAX); offset += STRING_LENGTH_MAX;
        
        // ===== Event information (offset 6572) =====
        uint lapsInEvent = a.ReadUInt32(offset); offset += 4;
        string trackLocation = ReadString(a, offset, STRING_LENGTH_MAX); offset += STRING_LENGTH_MAX;
        string trackVariation = ReadString(a, offset, STRING_LENGTH_MAX); offset += STRING_LENGTH_MAX;
        float trackLength = a.ReadSingle(offset); offset += 4;
        
        // ===== Timings (offset 6708) =====
        int numSectors = a.ReadInt32(offset); offset += 4;
        bool lapInvalidated = a.ReadByte(offset) != 0; offset += 4;  // bool + 3 pad
        float bestLapTime = a.ReadSingle(offset); offset += 4;
        float lastLapTime = a.ReadSingle(offset); offset += 4;
        float currentTime = a.ReadSingle(offset); offset += 4;
        float splitTimeAhead = a.ReadSingle(offset); offset += 4;
        float splitTimeBehind = a.ReadSingle(offset); offset += 4;
        float splitTime = a.ReadSingle(offset); offset += 4;
        float eventTimeRemaining = a.ReadSingle(offset); offset += 4;
        float personalFastestLapTime = a.ReadSingle(offset); offset += 4;
        float worldFastestLapTime = a.ReadSingle(offset); offset += 4;
        float currentSector1Time = a.ReadSingle(offset); offset += 4;
        float currentSector2Time = a.ReadSingle(offset); offset += 4;
        float currentSector3Time = a.ReadSingle(offset); offset += 4;
        float fastestSector1Time = a.ReadSingle(offset); offset += 4;
        float fastestSector2Time = a.ReadSingle(offset); offset += 4;
        float fastestSector3Time = a.ReadSingle(offset); offset += 4;
        float personalFastestSector1Time = a.ReadSingle(offset); offset += 4;
        float personalFastestSector2Time = a.ReadSingle(offset); offset += 4;
        float personalFastestSector3Time = a.ReadSingle(offset); offset += 4;
        float worldFastestSector1Time = a.ReadSingle(offset); offset += 4;
        float worldFastestSector2Time = a.ReadSingle(offset); offset += 4;
        float worldFastestSector3Time = a.ReadSingle(offset); offset += 4;
        
        // ===== Flags (offset 6800) =====
        uint highestFlagColour = a.ReadUInt32(offset); offset += 4;
        uint highestFlagReason = a.ReadUInt32(offset); offset += 4;
        
        // ===== Pit Info (offset 6808) =====
        uint pitMode = a.ReadUInt32(offset); offset += 4;
        uint pitSchedule = a.ReadUInt32(offset); offset += 4;
        
        // ===== Car State (offset 6816) =====
        uint carFlags = a.ReadUInt32(offset); offset += 4;
        float oilTempCelsius = a.ReadSingle(offset); offset += 4;
        float oilPressureKPa = a.ReadSingle(offset); offset += 4;
        float waterTempCelsius = a.ReadSingle(offset); offset += 4;
        float waterPressureKPa = a.ReadSingle(offset); offset += 4;
        float fuelPressureKPa = a.ReadSingle(offset); offset += 4;
        float fuelLevel = a.ReadSingle(offset); offset += 4;
        float fuelCapacity = a.ReadSingle(offset); offset += 4;
        float speed = a.ReadSingle(offset); offset += 4;
        float rpm = a.ReadSingle(offset); offset += 4;
        float maxRPM = a.ReadSingle(offset); offset += 4;
        float brake = a.ReadSingle(offset); offset += 4;
        float throttle = a.ReadSingle(offset); offset += 4;
        float clutch = a.ReadSingle(offset); offset += 4;
        float steering = a.ReadSingle(offset); offset += 4;
        int gear = a.ReadInt32(offset); offset += 4;
        int numGears = a.ReadInt32(offset); offset += 4;
        float odometerKM = a.ReadSingle(offset); offset += 4;
        bool antiLockActive = a.ReadByte(offset) != 0; offset += 4;
        int lastOpponentCollisionIndex = a.ReadInt32(offset); offset += 4;
        float lastOpponentCollisionMagnitude = a.ReadSingle(offset); offset += 4;
        bool boostActive = a.ReadByte(offset) != 0; offset += 4;
        float boostAmount = a.ReadSingle(offset); offset += 4;
        
        // ===== Motion vectors (offset 6912) =====
        float[] orientation = ReadFloatArray(a, offset, VEC_MAX); offset += 12;
        float[] localVelocity = ReadFloatArray(a, offset, VEC_MAX); offset += 12;
        float[] worldVelocity = ReadFloatArray(a, offset, VEC_MAX); offset += 12;
        float[] angularVelocity = ReadFloatArray(a, offset, VEC_MAX); offset += 12;
        float[] localAcceleration = ReadFloatArray(a, offset, VEC_MAX); offset += 12;
        float[] worldAcceleration = ReadFloatArray(a, offset, VEC_MAX); offset += 12;
        float[] extentsCentre = ReadFloatArray(a, offset, VEC_MAX); offset += 12;
        
        // ===== Wheels/Tyres (offset 6996) =====
        uint[] tyreFlags = ReadUInt32Array(a, offset, TYRE_MAX); offset += 16;
        uint[] terrain = ReadUInt32Array(a, offset, TYRE_MAX); offset += 16;
        float[] tyreY = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreRPS = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreSlipSpeed = ReadFloatArray(a, offset, TYRE_MAX); offset += 16; // mTyreSlipSpeed (OBSOLETE: still filled? GripChannels)
        float[] tyreTemp = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreGrip = ReadFloatArray(a, offset, TYRE_MAX); offset += 16; // mTyreGrip (OBSOLETE)
        float[] tyreHeightAboveGround = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreLateralStiffness = ReadFloatArray(a, offset, TYRE_MAX); offset += 16; // mTyreLateralStiffness (OBSOLETE)
        float[] tyreWear = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] brakeDamage = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] suspensionDamage = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] brakeTempCelsius = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreTreadTemp = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreLayerTemp = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreCarcassTemp = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreRimTemp = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreInternalAirTemp = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        
        // ===== Car Damage (offset 7284) =====
        uint crashState = a.ReadUInt32(offset); offset += 4;
        float aeroDamage = a.ReadSingle(offset); offset += 4;
        float engineDamage = a.ReadSingle(offset); offset += 4;
        
        // ===== Weather (offset 7296) =====
        float ambientTemperature = a.ReadSingle(offset); offset += 4;
        float trackTemperature = a.ReadSingle(offset); offset += 4;
        float rainDensity = a.ReadSingle(offset); offset += 4;
        float windSpeed = a.ReadSingle(offset); offset += 4;
        float windDirectionX = a.ReadSingle(offset); offset += 4;
        float windDirectionY = a.ReadSingle(offset); offset += 4;
        float cloudBrightness = a.ReadSingle(offset); offset += 4;
        
        // ===== PCars2 additions v8 (offset 7324) =====
        uint sequenceNumber = a.ReadUInt32(offset); offset += 4;
        float[] wheelLocalPositionY = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] suspensionTravel = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] suspensionVelocity = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] airPressure = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float engineSpeedRadS = a.ReadSingle(offset); offset += 4;
        float engineTorque = a.ReadSingle(offset); offset += 4;
        float[] wings = ReadFloatArray(a, offset, 2); offset += 8;
        float handBrake = a.ReadSingle(offset); offset += 4;
        
        // Per-participant race data arrays (64 entries each)
        // Sector times
        float[] pCurrentSector1Times = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        float[] pCurrentSector2Times = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        float[] pCurrentSector3Times = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        float[] pFastestSector1Times = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        float[] pFastestSector2Times = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        float[] pFastestSector3Times = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        float[] pFastestLapTimes = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        float[] pLastLapTimes = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        
        // Bool array: laps invalidated
        bool[] pLapsInvalidated = new bool[STORED_PARTICIPANTS_MAX];
        for (int i = 0; i < STORED_PARTICIPANTS_MAX; i++)
            pLapsInvalidated[i] = a.ReadByte(offset + i) != 0;
        offset += STORED_PARTICIPANTS_MAX;  // 64 bools = 64 bytes
        // Padding to align to 4 bytes (64 is already aligned)
        
        // Race states per participant
        uint[] pRaceStates = ReadUInt32Array(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        uint[] pPitModes = ReadUInt32Array(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        
        // Orientations [64][3]
        float[][] pOrientations = new float[STORED_PARTICIPANTS_MAX][];
        for (int i = 0; i < STORED_PARTICIPANTS_MAX; i++)
        {
            pOrientations[i] = ReadFloatArray(a, offset, VEC_MAX);
            offset += VEC_MAX * 4;
        }
        
        // Speeds
        float[] pSpeeds = ReadFloatArray(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        
        // Car names [64][64]
        string[] pCarNames = new string[STORED_PARTICIPANTS_MAX];
        for (int i = 0; i < STORED_PARTICIPANTS_MAX; i++)
        {
            pCarNames[i] = ReadString(a, offset, STRING_LENGTH_MAX);
            offset += STRING_LENGTH_MAX;
        }
        
        // Car class names [64][64]
        string[] pCarClassNames = new string[STORED_PARTICIPANTS_MAX];
        for (int i = 0; i < STORED_PARTICIPANTS_MAX; i++)
        {
            pCarClassNames[i] = ReadString(a, offset, STRING_LENGTH_MAX);
            offset += STRING_LENGTH_MAX;
        }
        
        // Additional race vars
        int enforcedPitStopLap = a.ReadInt32(offset); offset += 4;
        string translatedTrackLocation = ReadString(a, offset, STRING_LENGTH_MAX); offset += STRING_LENGTH_MAX;
        string translatedTrackVariation = ReadString(a, offset, STRING_LENGTH_MAX); offset += STRING_LENGTH_MAX;
        float brakeBias = a.ReadSingle(offset); offset += 4;
        float turboBoostPressure = a.ReadSingle(offset); offset += 4;
        
        // Tyre compound names [4][40]
        string[] tyreCompound = new string[TYRE_MAX];
        for (int i = 0; i < TYRE_MAX; i++)
        {
            tyreCompound[i] = ReadString(a, offset, TYRE_COMPOUND_NAME_LENGTH_MAX);
            offset += TYRE_COMPOUND_NAME_LENGTH_MAX;
        }
        
        // Per-participant pit schedules, flags, nationalities
        uint[] pPitSchedules = ReadUInt32Array(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        uint[] pHighestFlagColours = ReadUInt32Array(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        uint[] pHighestFlagReasons = ReadUInt32Array(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        uint[] pNationalities = ReadUInt32Array(a, offset, STORED_PARTICIPANTS_MAX); offset += STORED_PARTICIPANTS_MAX * 4;
        
        float snowDensity = a.ReadSingle(offset); offset += 4;
        
        // ===== AMS2 Additions v10 =====
        float sessionDuration = a.ReadSingle(offset); offset += 4;
        int sessionAdditionalLaps = a.ReadInt32(offset); offset += 4;
        
        // 3-zone tyre temps
        float[] tyreTempLeft = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreTempCenter = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        float[] tyreTempRight = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        
        // DRS
        uint drsState = a.ReadUInt32(offset); offset += 4;
        
        // Ride height
        float[] rideHeight = ReadFloatArray(a, offset, TYRE_MAX); offset += 16;
        
        // Input buttons
        uint joyPad0 = a.ReadUInt32(offset); offset += 4;
        uint dPad = a.ReadUInt32(offset); offset += 4;
        
        // ABS/TCS settings
        int antiLockSetting = a.ReadInt32(offset); offset += 4;
        int tractionControlSetting = a.ReadInt32(offset); offset += 4;
        
        // ERS
        int ersDeploymentMode = a.ReadInt32(offset); offset += 4;
        bool ersAutoModeEnabled = a.ReadByte(offset) != 0; offset += 4;
        
        // Clutch state
        float clutchTemp = a.ReadSingle(offset); offset += 4;
        float clutchWear = a.ReadSingle(offset); offset += 4;
        bool clutchOverheated = a.ReadByte(offset) != 0; offset += 4;
        bool clutchSlipping = a.ReadByte(offset) != 0; offset += 4;
        
        // Yellow flag & session
        int yellowFlagState = a.ReadInt32(offset); offset += 4;
        bool sessionIsPrivate = a.ReadByte(offset) != 0; offset += 4;
        int launchStage = a.ReadInt32(offset); offset += 4;

        // ===== Enrich participant data with per-participant arrays =====
        for (int i = 0; i < actualParticipants; i++)
        {
            participants[i].Speed = pSpeeds[i];
            participants[i].Orientation = pOrientations[i];
            participants[i].CarName = pCarNames[i];
            participants[i].CarClass = pCarClassNames[i];
            participants[i].RaceState = (RaceState)pRaceStates[i];
            participants[i].PitMode = (PitMode)pPitModes[i];
            participants[i].FastestLapTime = pFastestLapTimes[i];
            participants[i].LastLapTime = pLastLapTimes[i];
            participants[i].CurrentSector1Time = pCurrentSector1Times[i];
            participants[i].CurrentSector2Time = pCurrentSector2Times[i];
            participants[i].CurrentSector3Time = pCurrentSector3Times[i];
            participants[i].HighestFlag = pHighestFlagColours[i];
            participants[i].HighestFlagReason = pHighestFlagReasons[i];
            participants[i].Nationality = pNationalities[i];
            participants[i].LapInvalidated = pLapsInvalidated[i];
            participants[i].PitSchedule = (PitSchedule)pPitSchedules[i];
            participants[i].FastestSector1Time = pFastestSector1Times[i];
            participants[i].FastestSector2Time = pFastestSector2Times[i];
            participants[i].FastestSector3Time = pFastestSector3Times[i];
        }
        
        // ===== Build complete TelemetryData =====
        return new TelemetryData
        {
            Timestamp = DateTime.UtcNow,
            Version = version,
            BuildVersion = buildVersion,
            SequenceNumber = sequenceNumber,
            
            // Game State
            GameState = (GameState)gameState,
            SessionState = (SessionState)sessionState,
            RaceState = (RaceState)raceState,
            // The car state below (speed, inputs, tyres) is the viewed car's: in a replay or when spectating that is not the player.
            ViewingOtherCar = playerIdx != viewedIdx,
            
            // Track & Car
            TrackName = trackLocation,
            TrackVariation = trackVariation,
            TranslatedTrackName = translatedTrackLocation,
            TranslatedTrackVariation = translatedTrackVariation,
            CarName = carName,
            CarClass = carClassName,
            TrackLength = trackLength,
            
            // Position & Lap
            Position = (int)racePosition,
            NumParticipants = numParticipants,
            CurrentLap = (int)currentLap,
            LapsCompleted = (int)lapsCompleted,
            LapDistance = currentLapDistance,
            CurrentSector = currentSector,
            LapInvalidated = (playerIdx < pLapsInvalidated.Length) ? pLapsInvalidated[playerIdx] : lapInvalidated,
            PlayerName = playerName,
            
            // Timing — use per-participant arrays for local player (online-safe).
            // The global timing section (currentTime, bestLapTime, lastLapTime) is for
            // viewedParticipantIndex which can be a different player in online mode.
            // Per-participant arrays (pFastestLapTimes, pLastLapTimes) are always correct.
            // CurrentLapTime has no per-participant equivalent, so we use the global value
            // only when viewedParticipantIndex matches the local player; otherwise we fall
            // back to 0 (the delta system will skip frames with CurrentLapTime == 0).
            CurrentLapTime = (playerIdx == viewedIdx) ? currentTime : 0f,
            LastLapTime = (playerIdx < pLastLapTimes.Length) ? pLastLapTimes[playerIdx] : lastLapTime,
            BestLapTime = (playerIdx < pFastestLapTimes.Length) ? pFastestLapTimes[playerIdx] : bestLapTime,
            PersonalBestLapTime = (playerIdx < pFastestLapTimes.Length) ? pFastestLapTimes[playerIdx] : personalFastestLapTime,
            WorldBestLapTime = worldFastestLapTime,
            Sector1Time = currentSector1Time,
            Sector2Time = currentSector2Time,
            Sector3Time = currentSector3Time,
            FastestSector1 = fastestSector1Time,
            FastestSector2 = fastestSector2Time,
            FastestSector3 = fastestSector3Time,
            PersonalFastestSector1 = personalFastestSector1Time,
            PersonalFastestSector2 = personalFastestSector2Time,
            PersonalFastestSector3 = personalFastestSector3Time,
            WorldFastestSector1 = worldFastestSector1Time,
            WorldFastestSector2 = worldFastestSector2Time,
            WorldFastestSector3 = worldFastestSector3Time,
            NumSectors = numSectors,
            SplitTimeAhead = splitTimeAhead,
            SplitTimeBehind = splitTimeBehind,
            SplitTime = splitTime,
            SessionTimeRemaining = eventTimeRemaining,
            
            // Inputs - unfiltered for accuracy
            Throttle = unfilteredThrottle,
            Brake = unfilteredBrake,
            Steering = unfilteredSteering,
            Clutch = unfilteredClutch,
            Handbrake = handBrake,
            
            // Car State
            Speed = speed,
            RPM = rpm,
            MaxRPM = maxRPM,
            Gear = gear,
            NumGears = numGears,
            CarFlags = carFlags,
            ABSActive = antiLockActive,
            BoostActive = boostActive,
            BoostAmount = boostAmount,
            OdometerKM = odometerKM,
            EngineTorque = engineTorque,
            EngineSpeed = engineSpeedRadS,
            TurboBoostPressure = turboBoostPressure,
            BrakeBias = brakeBias, // AMS2 mBrakeBias: direct passthrough, displayed as front bias %
            AntiLockSetting = antiLockSetting,
            TractionControlSetting = tractionControlSetting,
            
            // Fuel
            FuelLevel = fuelLevel,
            FuelCapacity = fuelCapacity,
            FuelPressure = fuelPressureKPa,
            
            // Clutch state
            ClutchTemp = clutchTemp,
            ClutchWear = clutchWear,
            ClutchOverheated = clutchOverheated,
            ClutchSlipping = clutchSlipping,
            
            // Tyres - complete data
            TyreTemp = tyreTemp,
            TyreTempLeft = tyreTempLeft,
            TyreTempCenter = tyreTempCenter,
            TyreTempRight = tyreTempRight,
            TyreWear = tyreWear,
            TyrePressure = airPressure,
            BrakeTemp = brakeTempCelsius,
            BrakeDamage = brakeDamage,
            SuspensionDamage = suspensionDamage,
            SuspensionTravel = suspensionTravel,
            SuspensionVelocity = suspensionVelocity,
            RideHeight = rideHeight,
            TyreRPS = tyreRPS,
            TyreY = tyreY,
            TyreHeightAboveGround = tyreHeightAboveGround,
            TyreSlipSpeed = tyreSlipSpeed,
            TyreGrip = tyreGrip,
            TyreLateralStiffness = tyreLateralStiffness,
            TyreTreadTemp = tyreTreadTemp,
            TyreLayerTemp = tyreLayerTemp,
            TyreCarcassTemp = tyreCarcassTemp,
            TyreRimTemp = tyreRimTemp,
            TyreInternalAirTemp = tyreInternalAirTemp,
            TyreFlags = tyreFlags,
            Terrain = terrain,
            TyreCompound = tyreCompound,
            
            // Wings
            Wings = wings,
            
            // Motion & Physics
            Orientation = orientation,
            LocalVelocity = localVelocity,
            WorldVelocity = worldVelocity,
            AngularVelocity = angularVelocity,
            LocalAcceleration = localAcceleration,
            WorldAcceleration = worldAcceleration,
            ExtentsCentre = extentsCentre,
            WorldPosition = new float[] { playerPosX, playerPosY, playerPosZ },
            WheelLocalPositionY = wheelLocalPositionY,
            
            // Temperatures
            OilTemp = oilTempCelsius,
            OilPressure = oilPressureKPa,
            WaterTemp = waterTempCelsius,
            WaterPressure = waterPressureKPa,
            AmbientTemp = ambientTemperature,
            TrackTemp = trackTemperature,
            
            // Damage
            AeroDamage = aeroDamage,
            EngineDamage = engineDamage,
            CrashState = crashState,
            LastCollisionIndex = lastOpponentCollisionIndex,
            LastCollisionMagnitude = lastOpponentCollisionMagnitude,
            
            // Pit
            PitMode = (PitMode)pitMode,
            PitSchedule = (PitSchedule)pitSchedule,
            EnforcedPitStopLap = enforcedPitStopLap,
            
            // Flags
            HighestFlag = (FlagColour)highestFlagColour,
            FlagReason = (FlagReason)highestFlagReason,
            YellowFlagState = (YellowFlagState)yellowFlagState,
            
            // DRS & ERS
            DrsState = (DrsState)drsState,
            ErsDeploymentMode = (ErsDeploymentMode)ersDeploymentMode,
            ErsAutoMode = ersAutoModeEnabled,

            // Input state
            JoyPad0 = joyPad0,
            DPad = dPad,
            
            // Weather
            RainDensity = rainDensity,
            SnowDensity = snowDensity,
            WindSpeed = windSpeed,
            WindDirectionX = windDirectionX,
            WindDirectionY = windDirectionY,
            CloudBrightness = cloudBrightness,
            
            // Session
            SessionDuration = sessionDuration,
            SessionAdditionalLaps = sessionAdditionalLaps,
            LapsInEvent = lapsInEvent,
            SessionIsPrivate = sessionIsPrivate,
            LaunchStage = (LaunchStage)launchStage,
            
            // Participants
            Participants = participants
        };
    }

    private static string ReadString(MemoryMappedViewAccessor accessor, int offset, int maxLength)
    {
        byte[] bytes = new byte[maxLength];
        accessor.ReadArray(offset, bytes, 0, maxLength);
        int length = 0;
        while (length < maxLength && bytes[length] != 0) length++;
        return Encoding.UTF8.GetString(bytes, 0, length);
    }

    private static float[] ReadFloatArray(MemoryMappedViewAccessor accessor, int offset, int count)
    {
        float[] result = new float[count];
        for (int i = 0; i < count; i++)
            result[i] = accessor.ReadSingle(offset + (i * 4));
        return result;
    }

    private static uint[] ReadUInt32Array(MemoryMappedViewAccessor accessor, int offset, int count)
    {
        uint[] result = new uint[count];
        for (int i = 0; i < count; i++)
            result[i] = accessor.ReadUInt32(offset + (i * 4));
        return result;
    }

    public void Dispose()
    {
        Disconnect();
        GC.SuppressFinalize(this);
    }
}
