using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Leest Assetto Corsa Rally via de shared memory in de indeling van Assetto Corsa Competizione
/// (Local\acpmf_physics, acpmf_graphics, acpmf_static). Niets aan te zetten in de game.
///
/// Gemeten op een echte proef (30 september 2026, Wales Cwmbiga, tools/acr-probe): de physics-pagina is
/// gevuld zoals bij ACC, maar temperaturen zijn in kelvin, schade en bandenslijtage blijven nul en de
/// brandstof staat stil. Van de graphics-pagina vult ACR alleen het pakketnummer, de klok als tekst
/// ("08:40.467"), distanceTraveled en de positie van de auto; status, sessie, ronden, de klok in ms en
/// de genormaliseerde positie blijven nul. De statische pagina geeft auto, proef en de splinelengte.
///
/// Dus: de proeftijd komt uit de kloktekst. De klok start bij de start en blijft bij de finish staan terwijl
/// de auto doorrijdt naar de stopcontrole; zo is de finish te herkennen. De afstand op de proef is
/// distanceTraveled min de stand bij de start (daarvoor rijdt de auto al naar de startlijn).
/// </summary>
public sealed class AcrSharedMemoryReader : ITelemetryReader, IRallyStageSource
{
    public string GameName => "Assetto Corsa Rally";
    public static readonly string[] ProcessNames = { "acr" };

    private const string PhysicsName = "Local\\acpmf_physics";
    private const string GraphicsName = "Local\\acpmf_graphics";
    private const string StaticName = "Local\\acpmf_static";
    // Wat we lezen, niet de volle ACC-grootte: physics tot waterTemp, graphics tot de positie, static tot de splinelengte.
    public const int PhysicsBytes = 720, GraphicsBytes = 268, StaticBytes = 524;

    // Het physics-pakketnummer loopt zolang de game rekent. In het pauzemenu staat het stil; pas na zo lang stilstand
    // is de rit voorbij, zoals bij DiRT Rally 2.0 en Richard Burns Rally.
    private const long StaleMs = 10000;

    private readonly Func<bool> _isGameRunning;
    private readonly AcrStageState _stage = new();
    private MemoryMappedFile?[] _files = new MemoryMappedFile?[3];
    private MemoryMappedViewAccessor?[] _views = new MemoryMappedViewAccessor?[3];
    private bool _isConnected;
    private TelemetryData? _lastFrame;
    private int _lastPacket = int.MinValue;
    private long _lastPacketAt;

    public AcrSharedMemoryReader(Func<bool>? isGameRunning = null)
    {
        _isGameRunning = isGameRunning ?? IsGameProcessRunning;
    }

    public bool IsConnected => _isConnected;
    public bool TimesStages => true;
    /// <summary>ACR vult de schadevelden (nog) niet.</summary>
    public bool ReportsDamage => false;
    public event EventHandler<bool>? ConnectionChanged;

    public bool TryConnect()
    {
        if (!EnsureOpen()) return false;
        if (!TryReadBlocks(out var blocks)) return false;
        var (p, g, s) = blocks;
        return Map(p, g, s, new AcrStageState()) != null;
    }

    public void Disconnect()
    {
        Close();
        bool was = _isConnected;
        _isConnected = false;
        _lastFrame = null;
        _stage.Reset();
        if (was) ConnectionChanged?.Invoke(this, false);
    }

    public TelemetryData? ReadTelemetry()
    {
        if (!EnsureOpen()) return null;
        if (!TryReadBlocks(out var blocks)) return EndRide();
        var (p, g, s) = blocks;
        int packet = BitConverter.ToInt32(p, 0);
        long now = Environment.TickCount64;
        if (packet != _lastPacket)
        {
            _lastPacket = packet;
            _lastPacketAt = now;
        }
        var frame = now - _lastPacketAt < StaleMs ? Map(p, g, s, _stage) : null;
        if (frame == null)
        {
            var end = EndRide();
            if (end == null && !_isGameRunning()) Close();
            return end;
        }
        if (!_isConnected)
        {
            _isConnected = true;
            ConnectionChanged?.Invoke(this, true);
        }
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

    /// <summary>Wat de reader tussen frames onthoudt over de proef.</summary>
    public sealed class AcrStageState
    {
        /// <summary>distanceTraveled bij de start (m); NaN zolang de klok niet loopt.</summary>
        public float StartDistance = float.NaN;
        /// <summary>De eindtijd (s), NaN tot de finish.</summary>
        public float FinishTime = float.NaN;
        public float LastClock = float.NaN;
        public int LastGraphicsPacket = int.MinValue;
        /// <summary>distanceTraveled toen de klok voor het laatst veranderde.</summary>
        public float ClockChangedAt = float.NaN;
        /// <summary>Halverwege erbij gekomen: de afstand telt dan vanaf waar de auto verscheen.</summary>
        public bool JoinedLate;

        public void Reset()
        {
            StartDistance = float.NaN;
            FinishTime = float.NaN;
            LastClock = float.NaN;
            LastGraphicsPacket = int.MinValue;
            ClockChangedAt = float.NaN;
            JoinedLate = false;
        }
    }

    /// <summary>Zo ver rijdt de auto na de finish met stilstaande klok voordat het als finish telt (m).</summary>
    public const float FinishRollMeters = 5f;

    // Offsets (bytes), ACC-indeling.
    private const int PGas = 4, PBrake = 8, PGear = 16, PRpm = 20, PSteer = 24, PSpeed = 28, PVelocity = 32, PAccG = 44,
        PPressure = 88, PWheelSpeed = 104, PSuspension = 184, PHeading = 208, PPitch = 212, PRoll = 216, PAirTemp = 288,
        PRoadTemp = 292, PBrakeTemp = 348, PClutch = 364, PLocalVelocity = 568, PMaxRpm = 588, PTyreTemp = 696, PWaterTemp = 712,
        PWheelLoad = 72, PCamber = 168, PAligningTorque = 592, PSlipAngle = 656;
    private const int GPacket = 0, GClock = 12, GDistance = 156, GCarPosition = 256;
    private const int SCar = 68, STrack = 134, SSplineLength = 520;

    /// <summary>
    /// Zet de drie pagina's om naar TelemetryData (AMS2-vorm), of null als er niemand in de auto zit (menu,
    /// uitslag). Openbaar voor de tests.
    /// </summary>
    public static TelemetryData? Map(byte[] p, byte[] g, byte[] s, AcrStageState stage)
    {
        float F(byte[] b, int o)
        {
            float v = BitConverter.ToSingle(b, o);
            return float.IsFinite(v) ? v : 0f;
        }
        int I(byte[] b, int o) => BitConverter.ToInt32(b, o);
        float[] Four(int o) => new[] { F(p, o), F(p, o + 4), F(p, o + 8), F(p, o + 12) };
        float Celsius(float kelvin) => kelvin > 0f ? kelvin - 273.15f : 0f;
        float[] CelsiusFour(int o) => Four(o).Select(Celsius).ToArray();

        // Buiten de auto (menu, uitslag) staat het maximumtoerental op nul.
        if (I(p, PMaxRpm) <= 0) return null;

        int nativeStatus = I(g, 4);
        float speedKmh = MathF.Abs(F(p, PSpeed));
        string clockText = ReadWide(g, GClock, 15);
        float clock = ParseClock(clockText);
        var clockParts = clockText.Split(':');
        bool clockKnown = clockParts.Length is >= 1 and <= 3 && clockParts.All(part =>
            float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value) && value >= 0);
        float distance = F(g, GDistance);
        int graphicsPacket = I(g, GPacket);
        TrackStage(stage, clock, distance, speedKmh / 3.6f, graphicsPacket);
        bool finished = !float.IsNaN(stage.FinishTime);
        bool running = clock > 0f && !float.IsNaN(stage.StartDistance);

        float length = F(s, SSplineLength);
        var accG = new[] { F(p, PAccG), F(p, PAccG + 4), F(p, PAccG + 8) };
        var local = new[] { F(p, PLocalVelocity), F(p, PLocalVelocity + 4), F(p, PLocalVelocity + 8) };
        var t = new TelemetryData
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = (uint)I(p, 0),
            // The measured ACR build leaves this field zero. Zero does not prove either live or replay. If a later
            // build explicitly supplies the documented AC/ACC status, preserve that native evidence.
            GameState = nativeStatus == 1 ? GameState.IngameReplay : nativeStatus == 3 ? GameState.IngamePaused : GameState.IngamePlaying,
            SessionState = SessionState.TimeAttack,
            RaceState = RaceState.Racing,
            TrackName = ReadWide(s, STrack, 33) is { Length: > 0 } track ? track : "ACR stage",
            CarName = ReadWide(s, SCar, 33) is { Length: > 0 } car ? car : "ACR car",
            CarClass = "Rally",
            // De spline loopt van de tijdcontrole tot de stopcontrole: iets langer dan de proef zelf.
            TrackLength = length is > 100f and < 100_000f ? length : 0f,
            Position = 1,
            NumParticipants = 1,
            LapsCompleted = finished ? 1 : 0,
            CurrentLap = finished ? 2 : 1,
            LapDistance = running ? MathF.Max(0f, distance - stage.StartDistance) : 0f,
            CurrentLapTime = finished ? stage.FinishTime : MathF.Max(0f, clock),
            LastLapTime = finished ? stage.FinishTime : -1f,
            BestLapTime = -1f,
            PersonalBestLapTime = -1f,
            WorldBestLapTime = -1f,
            Sector1Time = -1f,
            Sector2Time = -1f,
            Sector3Time = -1f,
            Throttle = Math.Clamp(F(p, PGas), 0f, 1f),
            Brake = Math.Clamp(F(p, PBrake), 0f, 1f),
            Steering = Math.Clamp(F(p, PSteer), -1f, 1f),
            Clutch = 1f - Math.Clamp(F(p, PClutch), 0f, 1f), // zoals bij AC: de game geeft 1 = ingetrapt
            Speed = speedKmh / 3.6f,
            RPM = MathF.Max(0f, I(p, PRpm)),
            MaxRPM = I(p, PMaxRpm),
            Gear = I(p, PGear) - 1, // 0 = achteruit, 1 = vrij, 2 = eerste
            WaterTemp = Celsius(F(p, PWaterTemp)),
            AmbientTemp = Celsius(F(p, PAirTemp)),
            TrackTemp = Celsius(F(p, PRoadTemp)),
            WorldPosition = new[] { F(g, GCarPosition), F(g, GCarPosition + 4), F(g, GCarPosition + 8) },
            WorldVelocity = new[] { F(p, PVelocity), F(p, PVelocity + 4), F(p, PVelocity + 8) },
            // AMS2-assen: +x links, +y omhoog, +z achteruit. Gemeten: accG[0] is positief naar links, accG[2] positief
            // bij optrekken, localVelocity[2] positief vooruit.
            LocalVelocity = new[] { local[0], local[1], -local[2] },
            // localAngularVel at 296 as in AC's physics page, rad/s, [1] the yaw rate. Not seen in a drive yet: when the game
            // leaves it zero, nothing changes.
            AngularVelocity = new[] { F(p, 296), F(p, 300), F(p, 304) } is var spin && spin.All(float.IsFinite) ? spin : new float[3],
            // finalFF at 308, right after localAngularVel: the force feedback signal, scale unproven (TelemetryData.SteeringForceRaw)
            SteeringForceRaw = F(p, 308),
            LocalAcceleration = new[] { accG[0] * 9.81f, accG[1] * 9.81f, -accG[2] * 9.81f },
            Orientation = new[] { F(p, PPitch), F(p, PHeading), F(p, PRoll) },
            Participants = Array.Empty<ParticipantData>(),
        };
        t.TyrePressure = Four(PPressure);
        t.TyreRPS = Four(PWheelSpeed);
        t.SuspensionTravel = Four(PSuspension);
        // Grip per wheel and the aligning torque in the ACC layout (26 October 2026); what ACR fills, the GripChannels line says
        t.TyreSlipAngle = Four(PSlipAngle);
        t.TyreLoad = Four(PWheelLoad);
        t.TyreCamber = Four(PCamber).Select(r => r * (180f / MathF.PI)).ToArray();
        t.TyreAligningTorque = Four(PAligningTorque);
        t.BrakeTemp = CelsiusFour(PBrakeTemp);
        t.TyreTemp = CelsiusFour(PTyreTemp);
        t.TyreTempLeft = t.TyreTemp.ToArray();
        t.TyreTempCenter = t.TyreTemp.ToArray();
        t.TyreTempRight = t.TyreTemp.ToArray();
        t.Replay = new ReplayTelemetry
        {
            Active = nativeStatus == 1 ? true : nativeStatus == 2 ? false : null,
            PositionSeconds = clockKnown && float.IsFinite(clock) && clock >= 0 ? clock : null,
            FocusId = "acr:" + t.CarName,
            FocusWorldPosition = t.WorldPosition,
            // The graphics car position/clock and physics page are different sources. In the current build there is
            // no native proof that replay images and physics controls refer to the same recorded car.
            VehicleTelemetryAvailable = false,
            InputsAvailable = false,
            WheelTelemetryAvailable = false,
        };
        return t;
    }

    /// <summary>Start, finish en herstart uit de klok en de afstand.</summary>
    private static void TrackStage(AcrStageState stage, float clock, float distance, float speedMs, int graphicsPacket)
    {
        if (clock <= 0f)
        {
            // Voor de start, of opnieuw gestart: de klok staat op nul.
            if (!float.IsNaN(stage.LastClock)) stage.Reset();
            return;
        }
        if (!float.IsNaN(stage.LastClock) && clock < stage.LastClock - 1f) stage.Reset();
        if (float.IsNaN(stage.StartDistance))
        {
            // De klok loopt net: de auto staat (bijna) op de startlijn. Loopt hij al langer, dan kwam PitCrew er
            // halverwege bij; de afstand telt dan vanaf waar de auto verscheen en de proef is niet compleet.
            stage.JoinedLate = clock > 2f;
            stage.StartDistance = stage.JoinedLate ? 0f : distance - speedMs * clock;
            stage.ClockChangedAt = distance;
        }
        if (float.IsNaN(stage.FinishTime))
        {
            if (clock != stage.LastClock) stage.ClockChangedAt = distance;
            else if (graphicsPacket != stage.LastGraphicsPacket && distance - stage.ClockChangedAt > FinishRollMeters)
                stage.FinishTime = clock;
        }
        stage.LastClock = clock;
        stage.LastGraphicsPacket = graphicsPacket;
    }

    /// <summary>"08:40.467" of "1:02:03.456" naar seconden; 0 als het geen tijd is.</summary>
    public static float ParseClock(string text)
    {
        var parts = text.Trim().Split(':');
        if (parts.Length is < 1 or > 3) return 0f;
        float total = 0f;
        for (int i = 0; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0) return 0f;
            total = total * 60f + v;
        }
        return total;
    }

    private static string ReadWide(byte[] b, int offset, int chars)
    {
        if (offset + chars * 2 > b.Length) return "";
        var text = Encoding.Unicode.GetString(b, offset, chars * 2);
        int end = text.IndexOf('\0');
        return (end >= 0 ? text[..end] : text).Trim();
    }

    public static bool IsGameProcessRunning() => ProcessCheck.AnyRunning(ProcessNames);

    public void Dispose() => Disconnect();
}
