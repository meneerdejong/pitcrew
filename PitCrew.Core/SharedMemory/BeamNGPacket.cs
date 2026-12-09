using System.Runtime.InteropServices;
using System.Text;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Eén pakket van de PitCrew-koppeling in BeamNG (PitCrew.Services/Integrations/BeamNG/pitcrew.lua).
/// De volgorde en breedte van de velden moet exact gelijk zijn aan getStructDefinition
/// in dat Lua-bestand. Alle velden zijn 4 bytes (of een veelvoud), dus er is geen
/// opvulling en de offsets zijn eenvoudig op te tellen.
///
/// "PCB2" heeft achteraan de metingen van de omgeving erbij (muren en andere auto's,
/// voor de driftpunten). "PCB3" daarachter de wielen (grondcontact, eraf, lek) en de schade
/// per onderdeel, voor de destructie-modus en de schade in de drift-telling. "PCB4" daarachter
/// de stand van het spel uit de game-engine (pitcrew_game.lua): de missie, een laadscherm, en bij
/// een rallyproef de officiele tijd, afstand en lengte. "PCB5" daarachter de ronden van de speler in
/// een race van het spel (Time Trials) en de laatste notitie van de navigator. "PCB6" daarachter de schade die de
/// auto bij andere auto's aanrichtte (destructie-modus: een monstertruck sloopt de ander). "PCB7" adds explicitly available
/// native wheel/material and race observations. "PCB8" appends explicit native replay state and image time.
/// "PCB1" tot "PCB7" worden nog
/// gelezen: wie de koppeling in BeamNG nog niet bijgewerkt heeft rijdt gewoon door, alleen zonder wat er later
/// bij kwam.
/// </summary>
public sealed class BeamNGPacket
{
    /// <summary>Kleinste pakket dat gelezen wordt (PCB1, zonder omgevingsmetingen).</summary>
    public const int Size = 308;

    /// <summary>PCB2: hetzelfde pakket met dertien velden over de omgeving erachter.</summary>
    public const int SizeWithProximity = 360;

    /// <summary>PCB3: daarachter de wielen en de schade (18 velden, 72 bytes).</summary>
    public const int SizeWithDamage = 432;

    /// <summary>PCB4: daarachter de stand van het spel (missie, rallyproef; 164 bytes).</summary>
    public const int SizeWithGame = 596;

    /// <summary>PCB5: daarachter de ronden in een race van het spel en de laatste notitie (92 bytes).</summary>
    public const int SizeWithRace = 688;

    /// <summary>PCB6: daarachter de schade bij andere auto's (12 bytes).</summary>
    public const int SizeWithDealt = 700;
    /// <summary>PCB7: explicit availability, native wheel/material and mission observations (append-only).</summary>
    public const int SizeWithObservations = 912;
    /// <summary>PCB8: native replay state and image clock from the game-engine (append-only).</summary>
    public const int SizeWithReplay = 932;

    public static ReadOnlySpan<byte> Magic => "PCB1"u8;
    public static ReadOnlySpan<byte> MagicWithProximity => "PCB2"u8;
    public static ReadOnlySpan<byte> MagicWithDamage => "PCB3"u8;
    public static ReadOnlySpan<byte> MagicWithGame => "PCB4"u8;
    public static ReadOnlySpan<byte> MagicWithRace => "PCB5"u8;
    public static ReadOnlySpan<byte> MagicWithDealt => "PCB6"u8;
    public static ReadOnlySpan<byte> MagicWithObservations => "PCB7"u8;
    public static ReadOnlySpan<byte> MagicWithReplay => "PCB8"u8;

    /// <summary>Het nummer uit het label: 1 voor PCB1 tot 8 voor PCB8.</summary>
    public int Version { get; private init; } = 1;

    public uint Sequence { get; private init; }
    public float SimTime { get; private init; }
    public uint VehicleId { get; private init; }
    public string Vehicle { get; private init; } = "";
    public string Model { get; private init; } = "";
    public string Level { get; private init; } = "";
    public Vector3 Position { get; private init; }
    public Vector3 Velocity { get; private init; }
    public Vector3 Forward { get; private init; }
    public Vector3 Up { get; private init; }
    public float Rpm { get; private init; }
    public float MaxRpm { get; private init; }
    public int Gear { get; private init; }
    public float Throttle { get; private init; }
    public float Brake { get; private init; }
    public float Clutch { get; private init; }
    public float Handbrake { get; private init; }
    public float Steering { get; private init; }
    public float FuelRatio { get; private init; }
    public float FuelVolume { get; private init; }
    public float FuelCapacity { get; private init; }
    public float WheelSpeed { get; private init; }
    public float AirSpeed { get; private init; }
    public float WaterTemp { get; private init; }
    public float OilTemp { get; private init; }
    public float[] WheelAngularVelocity { get; private init; } = new float[4];
    public float[] WheelRadius { get; private init; } = new float[4];
    public float[] BrakeTemp { get; private init; } = new float[4];
    public uint Flags { get; private init; }
    public float Damage { get; private init; }

    // Omgeving (alleen PCB2). Afstanden zijn -1 als er niets gemeten is; nul zou
    // "raakt de muur" betekenen.
    public float WallLeft { get; private init; } = -1f;
    public float WallRight { get; private init; } = -1f;
    public float WallNearest { get; private init; } = -1f;
    public float WallBearing { get; private init; }
    public uint OtherCount { get; private init; }
    public float OtherGap { get; private init; } = -1f;
    public float OtherBearing { get; private init; }
    public float OtherHeading { get; private init; }
    public float OtherClosing { get; private init; }
    public float OtherSpeed { get; private init; }
    public float OtherSlip { get; private init; }
    public float VehicleWidth { get; private init; }
    public float VehicleLength { get; private init; }

    // Wielen en schade (alleen PCB3).
    /// <summary>Kracht op de grond per wiel (N), FL FR RL RR; nul in de lucht.</summary>
    public float[] WheelLoad { get; private init; } = new float[4];
    /// <summary>Bits 0-3 op de grond, 4-7 wiel eraf, 8-11 band lek, 15 alle vier gevonden.</summary>
    public uint WheelState { get; private init; }
    public float Destruction { get; private init; }
    public uint PartsDamaged { get; private init; }
    public uint PartsLost { get; private init; }
    public float AlignmentDamage { get; private init; }
    public uint AlignmentAxle { get; private init; }
    public string LastLostPart { get; private init; } = "";

    // De stand van het spel (alleen PCB4).
    /// <summary>De lopende missie, bv. "east_coast_usa/rallyStage/001-backroads"; leeg zonder.</summary>
    public string MissionId { get; private init; } = "";
    /// <summary>Soort missie: "rallyStage", "rallyLoop", "timeTrial" ...</summary>
    public string MissionType { get; private init; } = "";
    /// <summary>De naam zoals het spel hem toont (in de taal van het spel).</summary>
    public string MissionName { get; private init; } = "";
    /// <summary>1 missie, 2 missie start/stopt, 4 rallyproef, 8 klok loopt, 16 uitgereden, 32 scenario.</summary>
    public uint GameFlags { get; private init; }
    /// <summary>Officiele proeftijd (s), op 0,1 s.</summary>
    public float StageTime { get; private init; }
    public float StageDistance { get; private init; }
    public float StageLength { get; private init; }
    /// <summary>Telt op bij elke (her)start van een proef.</summary>
    public uint StageSerial { get; private init; }
    /// <summary>Keren teruggezet op de weg deze proef.</summary>
    public uint Recoveries { get; private init; }
    public uint Checkpoints { get; private init; }

    public bool InMission => (GameFlags & 1) != 0;
    /// <summary>Een missie start of stopt: laadscherm, overvloeier, auto's worden neergezet.</summary>
    public bool MissionTransition => (GameFlags & 2) != 0;
    /// <summary>Een rallyproef van het spel met tijd, afstand en lengte.</summary>
    public bool RallyStage => (GameFlags & 4) != 0 && StageLength > 0;
    public bool StageRunning => (GameFlags & 8) != 0;
    public bool StageComplete => (GameFlags & 16) != 0;

    // Ronden in een race van het spel en de navigator (alleen PCB5).
    public float RaceTime { get; private init; }
    /// <summary>Tijd in de lopende ronde (s).</summary>
    public float LapTime { get; private init; }
    /// <summary>Vorige ronde (s), 0 = nog geen.</summary>
    public float LastLapTime { get; private init; }
    public uint LapsCompleted { get; private init; }
    public uint LapCount { get; private init; }
    /// <summary>1 race bekend, 2 rondcircuit, 4 uitgereden, 8 loopt.</summary>
    public uint RaceFlags { get; private init; }
    /// <summary>De laatste notitie die de navigator voorlas, bv. "left 4 tightens"; leeg zonder.</summary>
    public string Pacenote { get; private init; } = "";
    public uint PacenoteSerial { get; private init; }

    // Schade bij andere auto's (alleen PCB6).
    /// <summary>
    /// Schade die andere auto's opliepen terwijl ze ons raakten of vlak daarna, opgeteld sinds de koppeling in deze auto
    /// begon (BeamNG's eigen schade-eenheid, zoals <see cref="Damage"/>). NaN zonder PCB6.
    /// </summary>
    public float DamageDealt { get; private init; } = float.NaN;
    /// <summary>Auto's met minstens 500 schade van ons.</summary>
    public uint CarsHit { get; private init; }
    /// <summary>Auto's met minstens 10.000 schade van ons: total loss.</summary>
    public uint CarsWrecked { get; private init; }

    // PCB7: absent, nonfinite or negative-sentinel values stay nullable. Legacy fields above keep their old semantics.
    public uint ObservationFlags { get; private set; }
    public uint[] WheelObservationFlags { get; private set; } = new uint[4];
    public int[]? ContactMaterial1Raw { get; private set; }
    public int[]? ContactMaterial2Raw { get; private set; }
    public float?[] DynamicRadiusM { get; private set; } = new float?[4];
    public float?[] TyreWidthM { get; private set; } = new float?[4];
    public float?[] ContactDepthM { get; private set; } = new float?[4];
    public float?[] LongitudinalSlipRaw { get; private set; } = new float?[4];
    public float?[] LateralSlipRaw { get; private set; } = new float?[4];
    public float?[] SlipEnergyRaw { get; private set; } = new float?[4];
    public float?[] PeakForceRaw { get; private set; } = new float?[4];
    public float?[] NativeWheelLoadN { get; private set; } = new float?[4];
    public int? NativeOnRoad { get; private set; }
    public int? NativeInvalidLap { get; private set; }
    public int? NativePlacement { get; private set; }
    public int? NativeSegment { get; private set; }
    /// <summary>Vehicle simulation seconds since the mailbox counter changed; this clock can pause with physics.</summary>
    public float? GameObservationAgeS { get; private set; }
    public uint? NativeWheelCount { get; private set; }
    public float? MeasuredBodyWidthM { get; private set; }
    public float? MeasuredBodyLengthM { get; private set; }

    // PCB8: the GE replay clock is clip time, not race time. Unknown mode never means live.
    public uint ReplayFlags { get; private set; }
    public bool? ReplayActive => (ReplayFlags & 1) != 0 ? (ReplayFlags & 2) != 0 : null;
    public bool? ReplayPaused => ReplayActive == true ? (ReplayFlags & 4) != 0 : null;
    public float? ReplayPositionSeconds { get; private set; }
    public float? ReplayPlaybackSpeed { get; private set; }
    public uint ReplaySerial { get; private set; }
    public uint? ReplayFocusVehicleId { get; private set; }

    /// <summary>Een race van het spel met de speler erin (Time Trials en dergelijke).</summary>
    public bool InRace => (RaceFlags & 1) != 0;
    public bool RaceClosed => (RaceFlags & 2) != 0;
    public bool RaceComplete => (RaceFlags & 4) != 0;

    /// <summary>Weten we welke wielen de grond raken? Pas vanaf PCB3, en alleen als alle vier gevonden zijn.</summary>
    public bool WheelContactKnown => Version >= 3 && (WheelState & 0x8000) != 0;
    /// <summary>Bits FL FR RL RR: dit wiel raakt de grond.</summary>
    public int WheelContact => (int)(WheelState & 0xF);
    public int WheelsBroken => (int)((WheelState >> 4) & 0xF);
    public int TyresDeflated => (int)((WheelState >> 8) & 0xF);

    public bool AbsActive => (Flags & 1) != 0;
    public bool TractionControlActive => (Flags & 2) != 0;
    public bool EngineRunning => (Flags & 4) != 0;

    public readonly record struct Vector3(float X, float Y, float Z)
    {
        public float Dot(Vector3 o) => X * o.X + Y * o.Y + Z * o.Z;
        public Vector3 Cross(Vector3 o) => new(Y * o.Z - Z * o.Y, Z * o.X - X * o.Z, X * o.Y - Y * o.X);
        public float Length => MathF.Sqrt(X * X + Y * Y + Z * Z);
        public static Vector3 operator -(Vector3 a, Vector3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vector3 operator *(Vector3 a, float s) => new(a.X * s, a.Y * s, a.Z * s);
    }

    /// <summary>Leest PCB1–PCB8, of null bij een onbekend label of een afgekapt pakket.</summary>
    public static BeamNGPacket? TryParse(ReadOnlySpan<byte> data)
    {
        if (data.Length < Size) return null;
        var label = data[..4];
        bool replay = label.SequenceEqual(MagicWithReplay);
        bool observations = replay || label.SequenceEqual(MagicWithObservations);
        bool dealt = observations || label.SequenceEqual(MagicWithDealt);
        bool race = dealt || label.SequenceEqual(MagicWithRace);
        bool game = race || label.SequenceEqual(MagicWithGame);
        bool damage = game || label.SequenceEqual(MagicWithDamage);
        bool proximity = damage || label.SequenceEqual(MagicWithProximity);
        if (!proximity && !label.SequenceEqual(Magic)) return null;
        if (proximity && data.Length < SizeWithProximity) return null;
        if (damage && data.Length < SizeWithDamage) return null;
        if (game && data.Length < SizeWithGame) return null;
        if (race && data.Length < SizeWithRace) return null;
        if (dealt && data.Length < SizeWithDealt) return null;
        if (observations && data.Length < SizeWithObservations) return null;
        if (replay && data.Length < SizeWithReplay) return null;

        var r = new Cursor(data, 4);

        // Volgorde van toewijzen = volgorde in het pakket; object-initializers
        // worden van boven naar beneden uitgevoerd.
        var packet = new BeamNGPacket
        {
            Sequence = r.U(),
            SimTime = r.F(),
            VehicleId = r.U(),
            Vehicle = r.S(48),
            Model = r.S(32),
            Level = r.S(48),
            Position = r.V(),
            Velocity = r.V(),
            Forward = r.V(),
            Up = r.V(),
            Rpm = r.F(),
            MaxRpm = r.F(),
            Gear = r.I(),
            Throttle = r.F(),
            Brake = r.F(),
            Clutch = r.F(),
            Handbrake = r.F(),
            Steering = r.F(),
            FuelRatio = r.F(),
            FuelVolume = r.F(),
            FuelCapacity = r.F(),
            WheelSpeed = r.F(),
            AirSpeed = r.F(),
            WaterTemp = r.F(),
            OilTemp = r.F(),
            WheelAngularVelocity = r.A(),
            WheelRadius = r.A(),
            BrakeTemp = r.A(),
            Flags = r.U(),
            Damage = r.F(),

            Version = replay ? 8 : observations ? 7 : dealt ? 6 : race ? 5 : game ? 4 : damage ? 3 : proximity ? 2 : 1,
            WallLeft = proximity ? r.F() : -1f,
            WallRight = proximity ? r.F() : -1f,
            WallNearest = proximity ? r.F() : -1f,
            WallBearing = proximity ? r.F() : 0f,
            OtherCount = proximity ? r.U() : 0u,
            OtherGap = proximity ? r.F() : -1f,
            OtherBearing = proximity ? r.F() : 0f,
            OtherHeading = proximity ? r.F() : 0f,
            OtherClosing = proximity ? r.F() : 0f,
            OtherSpeed = proximity ? r.F() : 0f,
            OtherSlip = proximity ? r.F() : 0f,
            VehicleWidth = proximity ? r.F() : 0f,
            VehicleLength = proximity ? r.F() : 0f,

            WheelLoad = damage ? r.A() : new float[4],
            WheelState = damage ? r.U() : 0u,
            Destruction = damage ? Math.Clamp(r.F(), 0f, 1f) : 0f,
            PartsDamaged = damage ? r.U() : 0u,
            PartsLost = damage ? r.U() : 0u,
            AlignmentDamage = damage ? Math.Clamp(r.F(), 0f, 1f) : 0f,
            AlignmentAxle = damage ? r.U() : 0u,
            LastLostPart = damage ? r.S(32) : "",

            MissionId = game ? r.S(64) : "",
            MissionType = game ? r.S(24) : "",
            MissionName = game ? r.S(48) : "",
            GameFlags = game ? r.U() : 0u,
            StageTime = game ? Math.Max(0f, r.F()) : 0f,
            StageDistance = game ? Math.Max(0f, r.F()) : 0f,
            StageLength = game ? Math.Max(0f, r.F()) : 0f,
            StageSerial = game ? r.U() : 0u,
            Recoveries = game ? r.U() : 0u,
            Checkpoints = game ? r.U() : 0u,

            RaceTime = race ? Math.Max(0f, r.F()) : 0f,
            LapTime = race ? Math.Max(0f, r.F()) : 0f,
            LastLapTime = race ? Math.Max(0f, r.F()) : 0f,
            LapsCompleted = race ? r.U() : 0u,
            LapCount = race ? r.U() : 0u,
            RaceFlags = race ? r.U() : 0u,
            Pacenote = race ? r.S(64) : "",
            PacenoteSerial = race ? r.U() : 0u,

            DamageDealt = dealt ? Math.Max(0f, r.F()) : float.NaN,
            CarsHit = dealt ? r.U() : 0u,
            CarsWrecked = dealt ? r.U() : 0u,
        };
        if (!observations) return packet;
        packet.ReadObservations(ref r);
        if (replay)
        {
            packet.ReplayFlags = r.U();
            var position = r.Optional(); var speed = r.Optional();
            packet.ReplaySerial = r.U();
            var focus = r.U();
            if ((packet.ReplayFlags & (1 | 2 | 8)) == (1 | 2 | 8) && position >= 0) packet.ReplayPositionSeconds = position;
            if ((packet.ReplayFlags & (1 | 2 | 16)) == (1 | 2 | 16) && speed >= 0) packet.ReplayPlaybackSpeed = speed;
            if ((packet.ReplayFlags & 32) != 0) packet.ReplayFocusVehicleId = focus;
        }
        return packet;
    }

    private void ReadObservations(ref Cursor r)
    {
        ObservationFlags = r.U();
        WheelObservationFlags = new[] { r.U(), r.U(), r.U(), r.U() };
        ContactMaterial1Raw = new[] { r.I(), r.I(), r.I(), r.I() };
        ContactMaterial2Raw = new[] { r.I(), r.I(), r.I(), r.I() };
        float?[] ReadArray(ref Cursor cursor, uint mask, bool positive = false)
        {
            var values = new float?[4];
            for (int i = 0; i < 4; i++)
            {
                float? value = cursor.Optional();
                if ((WheelObservationFlags[i] & (1 | mask)) == (1 | mask) && value.HasValue && (!positive || value > 0)) values[i] = value;
            }
            return values;
        }
        DynamicRadiusM = ReadArray(ref r, 4, true); TyreWidthM = ReadArray(ref r, 8, true);
        ContactDepthM = ReadArray(ref r, 16); LongitudinalSlipRaw = ReadArray(ref r, 32);
        LateralSlipRaw = ReadArray(ref r, 64); SlipEnergyRaw = ReadArray(ref r, 128);
        PeakForceRaw = ReadArray(ref r, 256); NativeWheelLoadN = ReadArray(ref r, 512);
        int onRoad = r.I(), invalid = r.I(), placement = r.I(), segment = r.I();
        bool gameKnown = (ObservationFlags & 4) != 0;
        NativeOnRoad = gameKnown && onRoad is 0 or 1 ? onRoad : null;
        NativeInvalidLap = gameKnown && invalid is 0 or 1 ? invalid : null;
        NativePlacement = gameKnown && placement >= 0 ? placement : null;
        NativeSegment = gameKnown && segment >= 0 ? segment : null;
        var age = r.Optional(); GameObservationAgeS = age >= 0 ? age : null;
        uint count = r.U(); NativeWheelCount = (ObservationFlags & 8) != 0 ? count : null;
        var width = r.Optional(); var length = r.Optional();
        MeasuredBodyWidthM = (ObservationFlags & 1) != 0 && width > 0 ? width : null;
        MeasuredBodyLengthM = (ObservationFlags & 2) != 0 && length > 0 ? length : null;
    }

    /// <summary>Source-labelled observations only; BeamNG's isOnRoad is not a universal penalty rule.</summary>
    public TrackLimitTelemetry ToTrackLimits()
    {
        var result = new TrackLimitTelemetry
        {
            Source = $"BeamNG.PCB{Version}", SourceVersion = Version >= 7 ? "observations-v1" : $"PCB{Version}",
            ObservedAtUtc = DateTime.UtcNow, SourceTimeSeconds = SimTime, SourceSequence = Sequence,
            TrackId = Level, LayoutId = MissionId, CarId = Model,
            LapValid = NativeInvalidLap is { } invalid ? invalid == 0 : null,
            Wheels = new WheelTrackTelemetry[4],
        };
        for (int i = 0; i < 4; i++)
        {
            var wheel = new WheelTrackTelemetry(); result.Wheels[i] = wheel;
            bool mapped = Version >= 7 && (WheelObservationFlags[i] & 1) != 0;
            if (mapped)
            {
                wheel.RadiusM = DynamicRadiusM[i]; wheel.WidthM = TyreWidthM[i];
                if ((WheelObservationFlags[i] & 2) != 0 && ContactMaterial1Raw != null && ContactMaterial2Raw != null)
                {
                    wheel.ContactMaterialId1 = ContactMaterial1Raw[i] >= 0 ? ContactMaterial1Raw[i] : null;
                    wheel.ContactMaterialId2 = ContactMaterial2Raw[i] >= 0 ? ContactMaterial2Raw[i] : null;
                    wheel.Channels["beamng.raw.contact_material_id1"] = ContactMaterial1Raw[i];
                    wheel.Channels["beamng.raw.contact_material_id2"] = ContactMaterial2Raw[i];
                }
                void Add(string name, float? value) { if (value is { } v) wheel.Channels[name] = v; }
                Add("beamng.dynamic_radius_m", DynamicRadiusM[i]); Add("beamng.contact_depth_m", ContactDepthM[i]);
                Add("beamng.longitudinal_slip_raw", LongitudinalSlipRaw[i]); Add("beamng.lateral_slip_raw", LateralSlipRaw[i]);
                Add("beamng.slip_energy_raw", SlipEnergyRaw[i]); Add("beamng.peak_force_raw", PeakForceRaw[i]);
                Add("beamng.wheel_load_n", NativeWheelLoadN[i]);
                if (NativeWheelLoadN[i] is { } load) { wheel.InContact = load > 50; wheel.Channels["beamng.contact_threshold_n"] = 50; }
                if ((WheelObservationFlags[i] & 1024) != 0 && WheelRadius[i] > 0) wheel.Channels["beamng.nominal_radius_m"] = WheelRadius[i];
            }
            else if (Version is >= 3 and < 7 && WheelContactKnown)
            {
                wheel.InContact = (WheelContact & (1 << i)) != 0;
                wheel.Channels["beamng.contact_threshold_n"] = 50;
                wheel.Channels["beamng.legacy_wheel_load_n"] = WheelLoad[i];
            }
        }
        if (Version >= 7)
        {
            result.Channels["beamng.body.width_measured"] = MeasuredBodyWidthM.HasValue ? 1 : 0;
            result.Channels["beamng.body.length_measured"] = MeasuredBodyLengthM.HasValue ? 1 : 0;
            if (MeasuredBodyWidthM is { } width) result.Channels["beamng.body.width_m"] = width;
            if (MeasuredBodyLengthM is { } length) result.Channels["beamng.body.length_m"] = length;
            if (NativeWheelCount is { } count) result.Channels["beamng.native_wheel_count"] = count;
            result.Channels["beamng.game_snapshot_available"] = (ObservationFlags & 4) != 0 ? 1 : 0;
            if (NativeOnRoad is { } road) result.Channels["beamng.race.is_on_road"] = road;
            if (NativeInvalidLap is { } invalidLap) result.Channels["beamng.race.invalid_lap"] = invalidLap;
            if (NativePlacement is { } place) result.Channels["beamng.race.placement"] = place;
            if (NativeSegment is { } segment) result.Channels["beamng.race.first_segment"] = segment;
            if (GameObservationAgeS is { } age) result.Channels["beamng.game_snapshot_age_s"] = age;
        }
        if (Version >= 4) { result.Channels["beamng.game_flags"] = GameFlags; result.Channels["beamng.checkpoints"] = Checkpoints; result.Channels["beamng.recoveries"] = Recoveries; }
        if (Version >= 5) result.Channels["beamng.race_flags"] = RaceFlags;
        return result;
    }

    /// <summary>De schade zoals de drift- en destructie-telling die willen, of null voor PCB1/PCB2.</summary>
    public VehicleDamage? ToDamage() => Version < 3 ? null : new VehicleDamage(
        Destruction, (int)PartsDamaged, (int)PartsLost, LastLostPart,
        AlignmentDamage, (int)AlignmentAxle, WheelsBroken, TyresDeflated);

    /// <summary>De omgeving zoals de drift-telling die wil hebben: -1 wordt "onbekend".</summary>
    public DriftProximity ToProximity() => new(
        Known(WallLeft), Known(WallRight), Known(WallNearest), WallBearing,
        (int)OtherCount, Known(OtherGap), OtherBearing, OtherHeading,
        OtherClosing, OtherSpeed, OtherSlip);

    private static float Known(float v) => v >= 0f ? v : float.NaN;

    private ref struct Cursor(ReadOnlySpan<byte> data, int offset)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _o = offset;

        public uint U() { var v = MemoryMarshal.Read<uint>(_data.Slice(_o, 4)); _o += 4; return v; }
        public int I() { var v = MemoryMarshal.Read<int>(_data.Slice(_o, 4)); _o += 4; return v; }
        public float F() { var v = MemoryMarshal.Read<float>(_data.Slice(_o, 4)); _o += 4; return Finite(v); }
        public float? Optional() { var v = MemoryMarshal.Read<float>(_data.Slice(_o, 4)); _o += 4; return float.IsFinite(v) ? v : null; }
        public string S(int size) { var v = Text(_data.Slice(_o, size)); _o += size; return v; }
        public Vector3 V() => new(F(), F(), F());
        public float[] A() => new[] { F(), F(), F(), F() };
    }

    // Een NaN uit het spel (bv. een deling door nul bij stilstand) mag niet door de
    // hele app heen lekken.
    private static float Finite(float v) => float.IsFinite(v) ? v : 0f;

    private static string Text(ReadOnlySpan<byte> bytes)
    {
        int len = bytes.IndexOf((byte)0);
        if (len < 0) len = bytes.Length;
        return Encoding.UTF8.GetString(bytes[..len]).Trim();
    }
}
