using System.IO.MemoryMappedFiles;
using System.Text;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Assetto Corsa EVO through its own shared memory: Local\acevo_pmf_physics, acevo_pmf_graphics and acevo_pmf_static, in the
/// layout of Kunos's SharedFileOut.h (documentation of 1 April 2026, sm_version 1.0). Nothing to switch on in the game. These
/// are not the acpmf_* pages that AC, ACC and ACR share: the physics page keeps their layout, the graphics and static pages are
/// new, and strings are one byte per character (UTF-8). Field offsets: tools/acevo-probe/AcEvoProbe/Layout.cs.
///
/// Measured on a race weekend at Spa (22 October 2026, game 0.9.1; tools/acevo-probe, reports/Assetto Corsa EVO support.md):
/// - The static page is written once per weekend: it said "Practice" through qualifying, warm-up and race. A new session shows
///   on the graphics page, where the phase leaves "Ended"; which kind of session it is comes from <see cref="SessionKindFor"/>.
/// - The race's final lap is not counted by total_lap_count; only last_laptime_ms changes. <see cref="EvoState"/> counts it.
///   A session's first crossing of the line (the out lap from the box) is no lap to the game; it is counted here as lap 1,
///   as AMS2 counts it.
/// - current_pos is only real in the race. gap_ahead/gap_behind, numberOfTyresOut and tyreWear stay 0.
/// - Physics tyreTempI/M/O and tcinAction/absInAction stay 0: tread temperatures and the TC/ABS lights come from graphics.
/// - is_in_pit_box flickers for about 10 s while the car stops; refuelling and repairs are instant jumps.
/// - Damage per zone on the graphics page is 0..1; the physics carDamage is the same ×100, uncapped.
/// - Axes as in AC: accG[0] positive to the left, accG[2] positive when accelerating, localVelocity[2] = +speed.
/// The other cars come as world positions only (car_coordinates: no names, positions or laps). They are not given as
/// participants (every coach that reads the field needs the names) but as <see cref="TelemetryData.OtherCars"/>, for Max's sides.
/// </summary>
public sealed class AcEvoSharedMemoryReader : ITelemetryReader
{
    public string GameName => "Assetto Corsa EVO";
    public static readonly string[] ProcessNames = { "AssettoCorsaEVO" };
    /// <summary>The shared-memory version the offsets were checked against.</summary>
    public const string VerifiedSmVersion = "1.0";

    private const string PhysicsName = @"Local\acevo_pmf_physics";
    private const string GraphicsName = @"Local\acevo_pmf_graphics";
    private const string StaticName = @"Local\acevo_pmf_static";
    public const int PhysicsBytes = 800, GraphicsBytes = 4900, StaticBytes = 208;

    // The physics packet runs while the game computes, also paused. When it stands still this long the game is gone or hung.
    private const long StaleMs = 10000;

    private readonly Func<bool> _isGameRunning;
    private readonly EvoState _state = new();
    private readonly EvoState _replayState = new();
    private bool _replayObserved;
    private readonly MemoryMappedFile?[] _files = new MemoryMappedFile?[3];
    private readonly MemoryMappedViewAccessor?[] _views = new MemoryMappedViewAccessor?[3];
    private bool _isConnected;
    private TelemetryData? _lastFrame;
    private int _lastPacket = int.MinValue;
    private long _lastPacketAt;

    public AcEvoSharedMemoryReader(Func<bool>? isGameRunning = null)
    {
        _isGameRunning = isGameRunning ?? IsGameProcessRunning;
    }

    public bool IsConnected => _isConnected;
    /// <summary>"shared memory 1.0, game 0.9.1" from the static page, once connected.</summary>
    public string Versions { get; private set; } = "";
    /// <summary>The game reports the shared-memory version the offsets were checked against.</summary>
    public bool LayoutVerified { get; private set; }
    public event EventHandler<bool>? ConnectionChanged;

    public bool TryConnect()
    {
        if (!EnsureOpen()) return false;
        if (!TryReadBlocks(out var blocks)) return false;
        var (p, g, s) = blocks;
        return Map(p, g, s, new EvoState()) != null;
    }

    public void Disconnect()
    {
        Close();
        bool was = _isConnected;
        _isConnected = false;
        _lastFrame = null;
        _state.Reset();
        _replayState.Reset();
        _replayObserved = false;
        if (was) ConnectionChanged?.Invoke(this, false);
    }

    public TelemetryData? ReadTelemetry()
    {
        if (!EnsureOpen()) return null;
        if (!TryReadBlocks(out var blocks)) return EndSession();
        var (p, g, s) = blocks;
        int packet = BitConverter.ToInt32(p, 0);
        long now = Environment.TickCount64;
        if (packet != _lastPacket)
        {
            _lastPacket = packet;
            _lastPacketAt = now;
        }
        int nativeStatus = BitConverter.ToInt32(g, GStatus);
        bool replay = nativeStatus == StatusReplay || nativeStatus == StatusPause && _replayObserved;
        if (replay && !_replayObserved) _replayState.Reset();
        _replayObserved = replay;
        var frame = now - _lastPacketAt < StaleMs ? Map(p, g, s, replay ? _replayState : _state) : null;
        if (frame == null)
        {
            var end = EndSession();
            if (end == null && !_isGameRunning()) Close();
            return end;
        }
        if (!_isConnected)
        {
            string sm = Text(s, SSmVersion, 15);
            Versions = $"shared memory {sm}, game {Text(s, SGameVersion, 15)}";
            LayoutVerified = sm == VerifiedSmVersion;
            _isConnected = true;
            ConnectionChanged?.Invoke(this, true);
        }
        _lastFrame = frame;
        return frame;
    }

    /// <summary>Back in the menu (or the game hung): the last frame once more as the front end, so the session is closed.</summary>
    private TelemetryData? EndSession()
    {
        var last = _lastFrame;
        _lastFrame = null;
        _state.Reset();
        _replayState.Reset();
        _replayObserved = false;
        if (_isConnected)
        {
            _isConnected = false;
            ConnectionChanged?.Invoke(this, false);
        }
        if (last == null) return null;
        last.GameState = GameState.FrontEnd;
        last.Replay = new ReplayTelemetry { Active = false };
        last.Speed = 0;
        return last;
    }

    private bool EnsureOpen()
    {
        if (_views[0] != null) return true;
        if (!_isGameRunning()) return false;
        try
        {
            var names = new[] { PhysicsName, GraphicsName, StaticName };
            for (int i = 0; i < 3; i++)
            {
                _files[i] = SharedMemoryMap.OpenRead(names[i]);
                _views[i] = _files[i]!.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            }
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            Close();
            return false;
        }
    }

    private (byte[] Physics, byte[] Graphics, byte[] Static) ReadBlocks()
    {
        byte[] Read(int i, int size)
        {
            SharedMemoryMap.Refresh(_files[i]);
            var bytes = new byte[size];
            var view = _views[i]!;
            if (view.Capacity < size) throw new IOException("Shared-memory page is shorter than its layout.");
            view.ReadArray(0, bytes, 0, (int)Math.Min(size, view.Capacity));
            return bytes;
        }
        return (Read(0, PhysicsBytes), Read(1, GraphicsBytes), Read(2, StaticBytes));
    }

    private bool TryReadBlocks(out (byte[] Physics, byte[] Graphics, byte[] Static) blocks)
    {
        try { blocks = ReadBlocks(); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Close(); blocks = default; return false; }
    }

    private void Close()
    {
        for (int i = 0; i < 3; i++)
        {
            _views[i]?.Dispose();
            _files[i]?.Dispose();
            _views[i] = null;
            _files[i] = null;
        }
    }

    /// <summary>What the reader keeps between frames: the session of the weekend, the laps the game leaves out, the pit visit.</summary>
    public sealed class EvoState
    {
        /// <summary>The static page as last seen: a new one is a new weekend (the first session).</summary>
        public string StaticKey = "";
        /// <summary>Sessions since the static page was written: 0 the first, then one more each time the phase leaves "Ended".</summary>
        public int SessionIndex;
        /// <summary>This session showed itself as a race (a lap total, the start lights, the leader finishing).</summary>
        public bool IsRace;
        public string LastPhase = "";
        public int LastTotalLaps;
        public int LastLapMs;
        /// <summary>Laps completed that total_lap_count did not count: the race's final lap.</summary>
        public int ExtraLaps;
        /// <summary>A new last lap time while total_lap_count stood still, waiting to see whether the counter follows.</summary>
        public bool LapPending;
        public long LapPendingAt;
        /// <summary>Graphics packet when total_lap_count last went up.</summary>
        public long TotalRoseAt = long.MinValue / 2;
        /// <summary>The car stopped in its box during this pit visit.</summary>
        public bool StoppedInBox;
        /// <summary>The car stood still in the pit lane on the frame before.</summary>
        public bool WasStanding;
        /// <summary>The session's first crossing (the out lap from the box) has been counted, or laps were driven already.</summary>
        public bool OutLapDone;
        public int OutLapMs;
        public int LastClockMs;
        /// <summary>The car has been out on the track this session (until then the box is the garage).</summary>
        public bool LeftGarage;
        public float MaxRpm;
        public bool Seen;

        public void Reset()
        {
            StaticKey = "";
            SessionIndex = 0;
            LastPhase = "";
            NewSession(keepKind: false);
            Seen = false;
        }

        internal void NewSession(bool keepKind)
        {
            if (!keepKind) IsRace = false;
            ExtraLaps = 0;
            LapPending = false;
            TotalRoseAt = long.MinValue / 2;
            StoppedInBox = false;
            WasStanding = false;
            OutLapDone = false;
            OutLapMs = 0;
            LeftGarage = false;
        }
    }

    /// <summary>
    /// Laps the counter missed are counted this many graphics packets (the game's frames) after the new lap time, if
    /// total_lap_count has not gone up by then: the two fields need not change in the same frame.
    /// </summary>
    public const int LapCountSlack = 30;

    // Offsets (bytes): physics in the AC/ACC layout, graphics and static as SharedFileOut.h for EVO (pack 4).
    private const int PPacket = 0, PGas = 4, PBrake = 8, PGear = 16, PRpm = 20, PSteer = 24, PSpeed = 28, PVelocity = 32,
        PAccG = 44, PPressure = 88, PWheelSpeed = 104, PTyreCore = 152, PSuspension = 184, PHeading = 208, PPitch = 212,
        PRoll = 216, PPitLimiter = 248, PRideHeight = 268, PAirTemp = 288, PRoadTemp = 292, PBrakeTemp = 348, PClutch = 364,
        PContactPoint = 420, PBrakeBias = 564, PLocalVelocity = 568, PMaxRpm = 588, PWaterTemp = 712,
        PWheelLoad = 72, PCamber = 168, PSlipAngle = 656, PAligningTorque = 592;
    private const int GPacket = 0, GStatus = 4, GFocusedId = 8, GPlayerId = 24, GTcActive = 45, GAbsActive = 46,
        GEngineRunning = 50, GHandbrake = 84, GOilTemp = 120, GCurrentLapMs = 188, GFuel = 196, GTyres = 220, GTyreSize = 256,
        GNpos = 1244, GDamage = 1260, GCarLocation = 1388, GTcLevel = 1872, GAbsLevel = 1874, GPitLimiterOn = 1910,
        GTotalLaps = 2384, GPosition = 2388, GDrivers = 2392, GLastLapMs = 2396, GBestLapMs = 2400, GFlag = 2404,
        GMaxGears = 2412, GPhase = 2476, GTimeLeftMs = 2524, GSessionLaps = 2544, GDriverName = 3020, GDriverSurname = 3053,
        GCarModel = 3086, GInPitBox = 3119, GInPitLane = 3120, GValidLap = 3121, GCarCoordinates = 3124, GActiveCars = 3852,
        GMaxFuel = 3928, GCarIds = 3940;
    // In a tyre state: the tread from inner to outer edge, the compound names.
    private const int TTreadLeft = 24, TTreadCentre = 28, TTreadRight = 32, TCompoundFront = 36, TCompoundRear = 69;
    private const int SSmVersion = 0, SGameVersion = 15, SSession = 32, SSessionName = 36, SSessions = 88, STrack = 136,
        STrackConfig = 169, STrackLength = 204;

    private const int StatusReplay = 1, StatusLive = 2, StatusPause = 3;
    private const int LocationPitLane = 1, LocationPitEntry = 2, LocationPitExit = 3, LocationTrack = 4;
    private const int SessionTimeAttack = 0;

    /// <summary>
    /// The three pages as TelemetryData (AMS2's shape), or null outside a session (the menu: status OFF, the static page empty).
    /// Public for the tests and tools/acevo-probe replay.
    /// </summary>
    public static TelemetryData? Map(byte[] p, byte[] g, byte[] s, EvoState state)
    {
        float F(byte[] b, int o)
        {
            if (o + 4 > b.Length) return 0f;
            float v = BitConverter.ToSingle(b, o);
            return float.IsFinite(v) ? v : 0f;
        }
        int I(byte[] b, int o) => o + 4 <= b.Length ? BitConverter.ToInt32(b, o) : 0;
        bool B(byte[] b, int o) => o < b.Length && b[o] != 0;
        float[] Floats(byte[] b, int o, int n) => Enumerable.Range(0, n).Select(i => F(b, o + i * 4)).ToArray();

        int status = I(g, GStatus);
        string track = Text(s, STrack, 33);
        if (status is not (StatusReplay or StatusLive or StatusPause) || track.Length == 0)
        {
            state.Reset();
            return null;
        }

        // ── the session of the weekend
        string sessionName = Text(s, SSessionName, 33);
        int sessions = I(s, SSessions);
        string staticKey = $"{track}|{Text(s, STrackConfig, 33)}|{sessionName}|{sessions}|{Text(s, SGameVersion, 15)}";
        string phase = Text(g, GPhase, 33);
        int totalLaps = I(g, GTotalLaps);
        int lastLapMs = I(g, GLastLapMs);
        long packet = (uint)I(g, GPacket);
        bool fresh = !state.Seen;
        if (staticKey != state.StaticKey)
        {
            state.Reset();
            state.StaticKey = staticKey;
            fresh = true;
        }
        else if (state.LastPhase == "Ended" && phase != "Ended")
        {
            state.SessionIndex++;
            state.NewSession(keepKind: false);
            fresh = true;
        }
        else if (totalLaps < state.LastTotalLaps)
        {
            state.NewSession(keepKind: true);   // the same session started over
            fresh = true;
        }
        state.LastPhase = phase;
        int sessionLaps = I(g, GSessionLaps);
        if (sessionLaps > 0 || phase.StartsWith("Start_", StringComparison.Ordinal) || phase.StartsWith("Overtime", StringComparison.Ordinal))
            state.IsRace = true;
        var kind = SessionKindFor(state.SessionIndex, state.IsRace, sessions, sessionName, I(s, SSession));

        // ── laps: total_lap_count, plus what it leaves out (the race's final lap)
        if (!fresh)
        {
            if (totalLaps > state.LastTotalLaps)
            {
                state.TotalRoseAt = packet;
                state.LapPending = false;
            }
            if (lastLapMs != state.LastLapMs && lastLapMs > 0 && totalLaps <= state.LastTotalLaps
                && packet - state.TotalRoseAt > LapCountSlack)
            {
                state.LapPending = true;
                state.LapPendingAt = packet;
            }
            if (state.LapPending && packet - state.LapPendingAt > LapCountSlack)
            {
                state.ExtraLaps++;
                state.LapPending = false;
            }
        }
        state.LastTotalLaps = totalLaps;
        state.LastLapMs = lastLapMs;
        state.Seen = true;

        // ── the out lap: the game's clock runs from the box, but its first crossing of a session is no lap to the game. AMS2
        // counts it: lap 1 there is the out lap, which the app keeps from the coaches. Counted the same way here, else the first
        // crossing looks like a lap that ended before its count (LMU's way, LapTracker), and every lap after it got the verdict
        // of the lap before; and with the timer hidden instead, the first flying lap was never whole in Jack's trace.
        int clockMs = I(g, GCurrentLapMs);
        if (totalLaps > 0 || lastLapMs > 0) state.OutLapDone = true;   // laps driven already (PitCrew came later)
        if (!fresh && !state.IsRace && !state.OutLapDone && clockMs < state.LastClockMs - 1000)
        {
            state.OutLapDone = true;
            state.OutLapMs = state.LastClockMs;
            state.ExtraLaps++;
        }
        state.LastClockMs = clockMs;
        int lapsCompleted = totalLaps + state.ExtraLaps;

        // ── the pit: the box flag flickers while the car stops, so only standing still in the pit lane counts as the stop
        float speedKmh = MathF.Abs(F(p, PSpeed));
        int location = I(g, GCarLocation);
        bool inBox = B(g, GInPitBox);
        if (location == LocationTrack) state.LeftGarage = true;
        if (location is not (LocationPitLane or LocationPitEntry or LocationPitExit)) state.StoppedInBox = false;
        // Standing: below 2 km/h, and once standing until 6 km/h (the car creeps into its box at 1-3 km/h).
        bool standing = speedKmh < (state.WasStanding ? 6f : 2f);
        if (location == LocationPitLane && standing && inBox) state.StoppedInBox = true;
        state.WasStanding = location == LocationPitLane && standing;
        PitMode pit = location switch
        {
            LocationPitEntry => PitMode.DrivingIntoPits,
            LocationPitLane when !state.LeftGarage => standing ? PitMode.InGarage : PitMode.DrivingOutOfGarage,
            LocationPitLane when standing && state.StoppedInBox => PitMode.InPit,
            LocationPitLane => state.StoppedInBox ? PitMode.DrivingOutOfPits : PitMode.DrivingIntoPits,
            LocationPitExit => state.LeftGarage ? PitMode.DrivingOutOfPits : PitMode.DrivingOutOfGarage,
            _ => PitMode.None,
        };

        // ── where the player is: the row of car_coordinates that has the player's id, else the middle of the tyres
        ulong U(int o) => o + 8 <= g.Length ? BitConverter.ToUInt64(g, o) : 0;
        ulong playerA = U(GPlayerId), playerB = U(GPlayerId + 8);
        int me = -1;
        for (int i = 0; i < 60 && (playerA | playerB) != 0; i++)
            if (U(GCarIds + i * 16) == playerA && U(GCarIds + i * 16 + 8) == playerB) { me = i; break; }
        float[] world = me >= 0 ? Floats(g, GCarCoordinates + me * 12, 3) : new float[3];
        if (me < 0)
            for (int w = 0; w < 4; w++)
                for (int ax = 0; ax < 3; ax++) world[ax] += F(p, PContactPoint + (w * 3 + ax) * 4) / 4f;

        // ── the other cars: where they are, under the id the game gives them (each row kept its car through every session of
        // the Spa weekend). Only when the player's own row is known: without it the player could be one of them.
        var others = new List<CarPosition>();
        for (int i = 0; i < 60 && me >= 0; i++)
        {
            ulong a = U(GCarIds + i * 16), b = U(GCarIds + i * 16 + 8);
            if (i == me || (a | b) == 0) continue;
            float x = F(g, GCarCoordinates + i * 12), y = F(g, GCarCoordinates + i * 12 + 4), z = F(g, GCarCoordinates + i * 12 + 8);
            if (x != 0f || z != 0f) others.Add(new CarPosition($"{a:x}-{b:x}", x, y, z));
        }

        // ── tyres: tread from the graphics page (inner edge "left", outer "right" per the header) as AMS2 gives them, left and
        // right as seen from the car: on the left wheels the left zone is the outer edge. On the Spa recording the edges were
        // within 1 °C of each other, so the side has not been confirmed by measurement.
        var tyreLeft = new float[4];
        var tyreCentre = new float[4];
        var tyreRight = new float[4];
        for (int w = 0; w < 4; w++)
        {
            int o = GTyres + w * GTyreSize;
            float inner = F(g, o + TTreadLeft), outer = F(g, o + TTreadRight);
            bool leftWheel = w is 0 or 2;
            tyreLeft[w] = leftWheel ? outer : inner;
            tyreRight[w] = leftWheel ? inner : outer;
            tyreCentre[w] = F(g, o + TTreadCentre);
        }
        string front = Text(g, GTyres + TCompoundFront, 33), rear = Text(g, GTyres + TCompoundRear, 33);

        // Ride height: metres on most cars, millimetres on some (the 296 GT3: 8..227). PitCrew's unit is AMS2's, centimetres
        // (Carlo's setup analysis and the bottoming watch): in metres every frame read as bottomed out (Spa replay, 22 October).
        float Centimetres(float h) => MathF.Abs(h) >= 1f ? h / 10f : h * 100f;
        float rideFront = Centimetres(F(p, PRideHeight)), rideRear = Centimetres(F(p, PRideHeight + 4));

        // The rev limit is 0 while paused: keep the last real one.
        float maxRpm = I(p, PMaxRpm);
        if (maxRpm > 0) state.MaxRpm = maxRpm;

        bool race = kind == SessionState.Race;
        float maxFuel = F(g, GMaxFuel), fuel = F(g, GFuel);
        var damage = Floats(g, GDamage, 9);
        var accG = Floats(p, PAccG, 3);
        var local = Floats(p, PLocalVelocity, 3);
        float Seconds(int ms) => ms > 0 ? ms / 1000f : -1f;
        uint carFlags = (B(g, GAbsActive) ? (uint)CarFlags.ABS : 0) | (B(g, GTcActive) ? (uint)CarFlags.TCS : 0)
                        | (B(g, GEngineRunning) ? (uint)CarFlags.EngineActive : 0)
                        | (I(p, PPitLimiter) != 0 || B(g, GPitLimiterOn) ? (uint)CarFlags.SpeedLimiter : 0);
        string driver = $"{Text(g, GDriverName, 33)} {Text(g, GDriverSurname, 33)}".Trim();
        ulong focusA = U(GFocusedId), focusB = U(GFocusedId + 8);
        int focusedRow = -1;
        for (int i = 0; i < 60 && (focusA | focusB) != 0; i++)
            if (U(GCarIds + i * 16) == focusA && U(GCarIds + i * 16 + 8) == focusB) { focusedRow = i; break; }
        float[]? focusedWorld = focusedRow >= 0 ? Floats(g, GCarCoordinates + focusedRow * 12, 3) : null;
        float trackLength = F(s, STrackLength);
        int timeLeftMs = I(g, GTimeLeftMs);

        var t = new TelemetryData
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = (uint)I(p, PPacket),
            Replay = new ReplayTelemetry
            {
                Active = status == StatusPause ? null : status == StatusReplay,
                FocusId = (focusA | focusB) != 0 ? $"EVO:{focusA:X16}{focusB:X16}" : "",
                FocusWorldPosition = focusedWorld,
                // The focused GUID is known, but replay physics export has not been qualified against that GUID.
                // Keep the source available for picture continuity without turning player physics into camera-car advice.
                VehicleTelemetryAvailable = false,
                InputsAvailable = false,
                WheelTelemetryAvailable = false,
            },
            GameState = status switch
            {
                StatusReplay => GameState.IngameReplay,
                StatusPause => GameState.IngamePaused,
                _ => GameState.IngamePlaying,
            },
            SessionState = kind,
            RaceState = phase.Length == 0 || phase == "Waiting_For_Start" || phase.StartsWith("Start_", StringComparison.Ordinal)
                ? RaceState.NotStarted
                : race && phase is "Waiting_For_PitBox" or "Ended" ? RaceState.Finished : RaceState.Racing,
            ViewingOtherCar = (playerA | playerB) != 0 && (focusA | focusB) != 0 && (focusA != playerA || focusB != playerB),
            TrackName = track,
            TrackVariation = Text(s, STrackConfig, 33),
            CarName = Text(g, GCarModel, 33),
            CarClass = "",
            TrackLength = trackLength is > 100f and < 100_000f ? trackLength : 0f,
            PlayerName = driver,
            // The race position only: outside the race the game's number means nothing (0, or counting up near the line).
            Position = race ? I(g, GPosition) : 0,
            NumParticipants = I(g, GDrivers),
            LapsCompleted = lapsCompleted,
            CurrentLap = lapsCompleted + 1,
            LapsInEvent = race && sessionLaps is > 0 and < 1000 ? (uint)sessionLaps : 0,
            LapDistance = F(g, GNpos) * (trackLength > 0 ? trackLength : 1f),
            LapInvalidated = !B(g, GValidLap),
            CurrentLapTime = MathF.Max(0f, clockMs / 1000f),
            // The out lap's time is the clock at the line (the game keeps no last lap time for it).
            LastLapTime = lastLapMs > 0 ? lastLapMs / 1000f : state.OutLapMs > 0 ? state.OutLapMs / 1000f : -1f,
            BestLapTime = Seconds(I(g, GBestLapMs)),
            PersonalBestLapTime = Seconds(I(g, GBestLapMs)),
            WorldBestLapTime = -1f,
            Sector1Time = -1f,
            Sector2Time = -1f,
            Sector3Time = -1f,
            SessionTimeRemaining = timeLeftMs > 0 ? timeLeftMs / 1000f : 0f,
            Throttle = Math.Clamp(F(p, PGas), 0f, 1f),
            Brake = Math.Clamp(F(p, PBrake), 0f, 1f),
            Steering = Math.Clamp(F(p, PSteer), -1f, 1f),
            Clutch = 1f - Math.Clamp(F(p, PClutch), 0f, 1f), // as in AC: the game gives 1 = pressed
            Handbrake = Math.Clamp(F(g, GHandbrake), 0f, 1f),
            Speed = speedKmh / 3.6f,
            RPM = MathF.Max(0f, I(p, PRpm)),
            MaxRPM = state.MaxRpm,
            Gear = I(p, PGear) - 1, // 0 = reverse, 1 = neutral, 2 = first
            NumGears = I(g, GMaxGears),
            CarFlags = carFlags,
            ABSActive = B(g, GAbsActive),
            AntiLockSetting = (sbyte)g[GAbsLevel],
            TractionControlSetting = (sbyte)g[GTcLevel],
            BrakeBias = F(p, PBrakeBias),
            FuelLevel = maxFuel > 0 ? Math.Clamp(fuel / maxFuel, 0f, 1f) : 0f,
            FuelCapacity = maxFuel,
            WaterTemp = F(p, PWaterTemp),
            OilTemp = F(g, GOilTemp),
            AmbientTemp = F(p, PAirTemp),
            TrackTemp = F(p, PRoadTemp),
            AeroDamage = damage.Take(5).Max(),
            TyresOut = -1, // numberOfTyresOut stays 0, also over the kerbs and on track-limit warnings
            HighestFlag = I(g, GFlag) switch
            {
                1 => FlagColour.WhiteSlowCar,
                2 => FlagColour.Green, // also after a spin, while the player may rejoin
                3 => FlagColour.Red,
                4 => FlagColour.Blue,
                5 => FlagColour.Yellow,
                6 => FlagColour.Black,
                7 => FlagColour.BlackAndWhite,
                8 => FlagColour.Chequered,
                9 => FlagColour.BlackOrangeCircle,
                _ => FlagColour.None, // 10, red-yellow stripes (slippery): no such flag in AMS2's set
            },
            PitMode = pit,
            WorldPosition = world,
            WorldVelocity = Floats(p, PVelocity, 3),
            // AMS2 axes: +x left, +y up, +z backwards. As in AC (measured on the Spa recording): accG[0] positive to the left,
            // accG[2] positive when accelerating, localVelocity[2] positive forward.
            LocalVelocity = new[] { local[0], local[1], -local[2] },
            // localAngularVel at 296 as in AC's physics page, rad/s, [1] the yaw rate (for the balance detector). Not seen
            // in a drive yet: when EVO leaves it zero, nothing changes.
            AngularVelocity = Floats(p, 296, 3) is { Length: 3 } spin && spin.All(float.IsFinite) ? spin : new float[3],
            // finalFF at 308 as in AC's physics page (not seen in EVO yet): scale unproven (TelemetryData.SteeringForceRaw)
            SteeringForceRaw = F(p, 308),
            LocalAcceleration = new[] { accG[0] * 9.81f, accG[1] * 9.81f, -accG[2] * 9.81f },
            Orientation = new[] { F(p, PPitch), F(p, PHeading), F(p, PRoll) },
            // No names, places or laps of the others: not given as participants, which every coach that follows the field reads
            // by name. Their positions are for the spotter's sides, in a world mirrored against AMS2's (measured on the Spa
            // weekend, tools/acevo-probe cars: the path bends right where x and z say left, while accG[0] points left).
            Participants = Array.Empty<ParticipantData>(),
            OtherCars = others.ToArray(),
            WorldMirrored = true,
            // "Overtime_Waiting_For_Others": the leader has finished; then the player's own finish
            LeaderFinished = race && (phase.StartsWith("Overtime", StringComparison.Ordinal) || phase is "Waiting_For_PitBox" or "Ended"),
        };
        t.TyrePressure = Floats(p, PPressure, 4);           // psi, as AC
        t.TyreRPS = Floats(p, PWheelSpeed, 4);
        t.TyreTemp = Floats(p, PTyreCore, 4);
        t.TyreTempLeft = tyreLeft;
        t.TyreTempCenter = tyreCentre;
        t.TyreTempRight = tyreRight;
        t.TyreCompound = new[] { front, front, rear, rear };
        t.BrakeTemp = Floats(p, PBrakeTemp, 4);
        t.SuspensionTravel = Floats(p, PSuspension, 4);
        // Grip per wheel in the AC/ACC layout (26 October 2026); whether EVO fills them, the GripChannels line in sync.log says
        t.TyreSlipAngle = Floats(p, PSlipAngle, 4);
        t.TyreLoad = Floats(p, PWheelLoad, 4);
        t.TyreCamber = Floats(p, PCamber, 4).Select(r => r * (180f / MathF.PI)).ToArray();
        t.TyreAligningTorque = Floats(p, PAligningTorque, 4);
        t.SuspensionDamage = damage.Skip(5).Take(4).ToArray();
        t.RideHeight = new[] { rideFront, rideFront, rideRear, rideRear };
        return t;
    }

    /// <summary>
    /// The kind of session. The static page names only the first session of a weekend, so: a race shows itself (a lap total,
    /// the start lights, the leader finishing); the first session goes by its name; of the sessions after it and before the
    /// race, the second of a weekend of three or more is qualifying (practice, qualifying, warm-up, race) and the rest practice.
    /// </summary>
    public static SessionState SessionKindFor(int index, bool race, int sessions, string firstSessionName, int firstSessionType)
    {
        if (race) return SessionState.Race;
        if (index > 0) return index == 1 && sessions >= 3 ? SessionState.Qualify : SessionState.Practice;
        string name = firstSessionName.ToLowerInvariant();
        if (name.Contains("qual")) return SessionState.Qualify;
        if (name.Contains("race")) return SessionState.Race;
        if (name.Contains("pract") || name.Contains("warm")) return SessionState.Practice;
        return sessions <= 1 && firstSessionType == SessionTimeAttack ? SessionState.TimeAttack : SessionState.Practice;
    }

    private static string Text(byte[] b, int offset, int length)
    {
        if (offset + length > b.Length) return "";
        int end = Array.IndexOf(b, (byte)0, offset, length);
        return Encoding.UTF8.GetString(b, offset, (end >= 0 ? end : offset + length) - offset).Trim();
    }

    public static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ProcessNames);

    public void Dispose() => Disconnect();
}
