using System.Numerics;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.Destruction;

/// <summary>
/// Scoort de destructie-modus (monstertrucks in BeamNG), los van game, HUD en coach: er gaan
/// frames in (StuntFrame), er komen punten, statistieken en gebeurtenissen uit.
///
/// Twee scores:
///  - Destructie: sloop die niet meer weg kan. Hoeveel van de truck kapot is (naar de waarde van
///    de onderdelen: 100% = 10.000 punten), plaatwerkdelen die eraf gaan, over de kop gaan, en vooral
///    wat je andere auto's aandoet: hun schade terwijl ze jou raken (BeamNG-koppeling PCB6, 0,2 punt per
///    eenheid) en 1.500 extra voor een auto die total loss is. Een oudere koppeling meldt die schade niet:
///    dan telt een klap met een voertuig binnen 1,5 m als platrijden (300 punten).
///    (2 oktober: de runs telden alleen de eigen truck, een geplette auto leverde 300 punten op.)
///  - Stijl: stunts, in een combo. Een sprong (vanaf 0,5 s in de lucht: luchttijd, hoogte en
///    afstand) met flips achterover of voorover, barrel rolls en 360's in de lucht; op de grond
///    wheelies, nose wheelies, rijden op twee wielen aan één kant, donuts, en een "save": bijna
///    om, en toch weer op vier wielen. Elke stunt binnen 3 s van de vorige verhoogt de
///    vermenigvuldiger (+0,5, tot ×5). De combo wordt bijgeschreven als er 3 s niets meer
///    gebeurt, en is kwijt bij een landing op het dak of de zijkant of als de truck omligt.
///
/// In de lucht: geen wiel raakt de grond en de truck valt vrij (versnelling omlaag). Zo is een
/// truck die op zijn dak ligt (ook geen wielcontact) niet "in de lucht". Draaiingen worden per
/// frame exact uit de oriëntatie berekend (voor- en bovenvector), in de assen van de truck:
/// om de dwarsas is een flip (neus omhoog = achterover), om de lengteas een roll, om de hoogteas
/// een 360. Een flip telt vanaf 300°: niemand landt precies op 360.
/// </summary>
public sealed class DestructionScorer
{
    // ── lucht ──
    public const float AirDebounceSeconds = 0.12f;
    /// <summary>Korter in de lucht is een hobbel, geen sprong.</summary>
    public const float MinAirSeconds = 0.5f;
    public const float AirPointsPerSecond = 150f;
    public const float HeightPointsPerMeter = 40f;
    public const float DistancePointsPerMeter = 4f;
    public const float BigAirSeconds = 1.5f;
    public const float BigAirHeight = 5f;
    public const float FlipToleranceDeg = 60f;
    public const float AirSpinToleranceDeg = 45f;
    public const float BackflipPoints = 1500f;
    public const float FrontflipPoints = 2000f;
    public const float BarrelRollPoints = 1200f;
    public const float AirSpinPoints = 800f;
    /// <summary>Rechtop geland: de bovenkant wijst minstens zo ver omhoog (cos 53°).</summary>
    public const float UprightUpZ = 0.6f;
    // Vrije val: de verticale versnelling ligt dan rond -9,8. Daarboven wordt de truck gedragen.
    private const float FreeFallAccel = -5f;
    private const float SupportedAccel = -3f;
    private const float SupportedSeconds = 0.3f;

    // ── grond ──
    public const float PoseMinSeconds = 0.7f;
    public const float PoseGraceSeconds = 0.2f;
    public const float PoseMinSpeedKmh = 5f;
    public const float WheeliePointsPerSecond = 250f;
    public const float NoseWheeliePointsPerSecond = 350f;
    public const float TwoWheelsPointsPerSecond = 400f;
    public const float DonutMinYawRateDeg = 120f;
    public const float DonutDropYawRateDeg = 60f;
    public const float DonutMinSpeedKmh = 3f;
    public const float DonutPoints = 300f;
    public const float SaveTiltDeg = 60f;
    public const float SaveRecoverTiltDeg = 25f;
    public const float SaveWindowSeconds = 4f;
    public const float SavePoints = 500f;
    public const float RolloverTiltDeg = 100f;
    public const float RolloverHoldSeconds = 1.5f;

    // ── combo ──
    public const float ComboGapSeconds = 3f;
    public const float ComboStep = 0.5f;
    public const float MaxComboMultiplier = 5f;

    // ── sloop ──
    public const float DestructionPointsPerUnit = 10000f;
    public const float PartLostPoints = 400f;
    public const float CrushPoints = 300f;
    public const float CrushGap = 1.5f;
    public const float CrushMinSpeedKmh = 10f;
    public const float CrushCooldownSeconds = 1f;
    public const float RolloverPoints = 500f;

    // ── schade bij anderen (PCB6) ──
    /// <summary>
    /// Punten per eenheid schade die een andere auto door jou oploopt. De eenheid is BeamNG's eigen (beamstate.damage):
    /// zijn verkeer noemt 500 flinke schade, de bezorgmissies kleuren vanaf 5.000 rood. Een auto met 50.000 schade
    /// (plat) is dan 10.000 punten, net zoveel als je eigen truck helemaal slopen.
    /// </summary>
    public const float DealtPointsPerDamage = 0.2f;
    /// <summary>Zoveel schade bij anderen in één aanrijding is een treffer die op het scherm en bij Jack komt.</summary>
    public const float HitMinDamage = 1000f;
    /// <summary>Zo lang geen nieuwe schade bij anderen: de aanrijding is voorbij.</summary>
    public const float HitSettleSeconds = 0.6f;
    public const float WreckPoints = 1500f;

    /// <summary>Schade-energie in één frame vanaf waar het een klap is (J, zoals BeamNG die meldt).</summary>
    public float CollisionThreshold { get; set; } = 300f;

    public enum Pose { None, Wheelie, NoseWheelie, TwoWheels }

    public DestructionRunStats Stats { get; } = new();
    public event EventHandler<StuntEvent>? Event;

    /// <summary>Meldt het spel de schade die je anderen aandoet (PCB6)? Zo niet, dan telt platrijden op afstand.</summary>
    public bool DamageDealtKnown { get; private set; }

    /// <summary>Hoeveel van de truck kapot is (0..1), uit het laatste frame.</summary>
    public float DestructionMeter { get; private set; }
    public bool InAir => _inAir;
    public bool ComboActive => _comboActive;
    public float ComboPoints { get; private set; }
    public int ComboTricks { get; private set; }
    public float ComboMultiplier { get; private set; } = 1f;
    /// <summary>Hoe lang de truck nu in de lucht is (s), 0 op de grond.</summary>
    public float AirTime => _inAir ? _noContact : 0f;
    /// <summary>Hoeveel tijd er nog is voor de volgende stunt voordat de combo wordt bijgeschreven (0..1).</summary>
    public float ComboTimeLeft => _comboActive ? Math.Clamp(1f - _comboGap / ComboGapSeconds, 0f, 1f) : 0f;

    private bool _hasPrev;
    private float _prevSimTime;
    private Vector3 _prevPos, _prevVel, _prevFwd, _prevUp, _prevRight;
    private float _accelZ;

    private float _noContact;
    private bool _inAir;
    private float _supported;
    private Vector3 _takeoffPos;
    private float _airMaxZ;
    private float _airPitch, _airRoll, _airYaw;

    private Pose _pose;
    private float _poseTime, _poseGap;

    private float _donutYaw, _donutDrop;

    private bool _nearRoll;
    private float _nearRollTime;
    private float _overTime, _uprightTime;
    private bool _rolledOver;

    private bool _comboActive;
    private float _comboGap;

    private VehicleDamage? _prevDamage;
    private float _crushCooldown;

    private float _prevDealt = float.NaN;
    private int _prevWrecked;
    // De lopende aanrijding: schade bij anderen, de punten daarvoor, auto's total loss, en wanneer er voor het laatst
    // schade bij kwam (speltijd).
    private float _hitDamage, _hitPoints, _hitLastTime;
    private int _hitWrecks;

    public void Reset()
    {
        Stats.Clear();
        _hasPrev = false;
        DestructionMeter = 0;
        _prevDamage = null;
        _crushCooldown = 0;
        DamageDealtKnown = false;
        _prevDealt = float.NaN;
        _prevWrecked = 0;
        _hitDamage = _hitPoints = _hitLastTime = 0;
        _hitWrecks = 0;
        ClearCombo();
        ResetMotion();
    }

    /// <summary>Verwerkt één frame. De tijd komt uit het frame zelf: dubbele frames tellen niet.</summary>
    public void Update(StuntFrame f)
    {
        TrackDamage(f);
        TrackDealt(f);

        if (!_hasPrev)
        {
            Remember(f);
            return;
        }
        float dt = f.SimTime - _prevSimTime;
        if (dt == 0f) return; // hetzelfde pakket nog eens
        if (dt < 0f || dt > 0.5f)
        {
            // Voertuig gereset (speltijd begint opnieuw) of een hapering: wat liep is voorbij.
            ResetMotion();
            Remember(f);
            return;
        }

        var forward = Normalize(f.Forward, _prevFwd);
        var up = Normalize(f.Up, _prevUp);
        var right = Normalize(Vector3.Cross(forward, up), _prevRight);
        var rotation = RotationDeg(_prevRight, _prevFwd, _prevUp, right, forward, up);
        float pitch = Vector3.Dot(rotation, right);   // + = neus omhoog (achterover)
        float roll = Vector3.Dot(rotation, forward);
        float yaw = Vector3.Dot(rotation, up);
        float speedKmh = f.Velocity.Length() * 3.6f;
        float tiltDeg = MathF.Acos(Math.Clamp(up.Z, -1f, 1f)) * 180f / MathF.PI;
        float accelZ = (f.Velocity.Z - _prevVel.Z) / dt;
        _accelZ += (accelZ - _accelZ) * 0.5f;
        _crushCooldown = MathF.Max(0f, _crushCooldown - dt);

        TrackCrush(f, speedKmh);
        TrackTilt(dt, tiltDeg, f);

        if (f.WheelContactKnown)
        {
            int c = f.WheelContact;
            if (c == 0)
                TrackAir(dt, f, pitch, roll, yaw);
            else
            {
                if (_inAir) Land(f, up, onWheels: true);
                ClearAir();
                TrackPose(dt, c, speedKmh);
                TrackDonut(dt, c, speedKmh, yaw);
                TrackSave(c, tiltDeg);
            }
        }

        if (_comboActive && !_inAir && _pose == Pose.None && _pendingJump == null)
        {
            _comboGap += dt;
            if (_comboGap >= ComboGapSeconds) BankCombo();
        }

        Stats.MaxSpeedKmh = MathF.Max(Stats.MaxSpeedKmh, speedKmh);
        Stats.Seconds += dt;
        Remember(f);
    }

    /// <summary>Rondt de run af: een lopende stunt en combo worden nog bijgeschreven.</summary>
    public DestructionRunStats Finish()
    {
        EndHit();
        EndPose();
        if (_comboActive) BankCombo();
        return Stats;
    }

    // ─── sloop ────────────────────────────────────────────────────────────

    private void TrackDamage(StuntFrame f)
    {
        var d = f.Damage;
        DestructionMeter = d.Destruction;
        Stats.MaxDestruction = MathF.Max(Stats.MaxDestruction, d.Destruction);
        var prev = _prevDamage;
        _prevDamage = d;
        if (prev == null) return;
        // Na een reset (repareren) begint de telling vanaf de nieuwe stand; dat is geen min.
        float rise = d.Destruction - prev.Destruction;
        if (rise > 0f) AddDestruction(rise * DestructionPointsPerUnit);
        int lost = d.PartsLost - prev.PartsLost;
        if (lost > 0)
        {
            Stats.PartsLost += lost;
            float points = AddDestruction(lost * PartLostPoints);
            Raise(new StuntEvent(StuntEventKind.PartLost, points, 1f, lost, d.LastLostPart));
        }
    }

    /// <summary>
    /// Wat andere auto's door ons aan schade opliepen (PCB6): de punten lopen meteen op, de melding komt als de aanrijding
    /// voorbij is (<see cref="HitSettleSeconds"/> geen nieuwe schade), met de schade van die hele aanrijding.
    /// </summary>
    private void TrackDealt(StuntFrame f)
    {
        if (float.IsNaN(f.DamageDealt)) return;
        DamageDealtKnown = true;
        if (_hitDamage > 0f && (f.SimTime - _hitLastTime >= HitSettleSeconds || f.SimTime < _hitLastTime)) EndHit();

        float prevDealt = _prevDealt;
        int prevWrecked = _prevWrecked;
        _prevDealt = f.DamageDealt;
        _prevWrecked = f.CarsWrecked;
        // Eerste frame, of de telling begon opnieuw (een andere auto, de mod opnieuw geladen): vanaf hier tellen.
        if (float.IsNaN(prevDealt) || f.DamageDealt < prevDealt) return;

        float rise = f.DamageDealt - prevDealt;
        if (rise > 0f)
        {
            Stats.DamageDealt += rise;
            _hitPoints += AddDestruction(rise * DealtPointsPerDamage);
            _hitDamage += rise;
            _hitLastTime = f.SimTime;
        }
        int wrecked = f.CarsWrecked - prevWrecked;
        if (wrecked > 0)
        {
            Stats.CarsWrecked += wrecked;
            _hitPoints += AddDestruction(wrecked * WreckPoints);
            _hitWrecks += wrecked;
            _hitLastTime = f.SimTime;
        }
    }

    /// <summary>Een aanrijding is voorbij: een auto total loss, of een flinke klap bij de ander, komt als gebeurtenis.</summary>
    private void EndHit()
    {
        if (_hitWrecks > 0)
        {
            Stats.Crushes++;
            Raise(new StuntEvent(StuntEventKind.Wreck, _hitPoints, 1f, _hitDamage, null));
        }
        else if (_hitDamage >= HitMinDamage)
        {
            Stats.Crushes++;
            Raise(new StuntEvent(StuntEventKind.Crush, _hitPoints, 1f, _hitDamage));
        }
        _hitDamage = _hitPoints = 0f;
        _hitWrecks = 0;
    }

    /// <summary>Zonder PCB6: een klap met een voertuig vlakbij is platrijden.</summary>
    private void TrackCrush(StuntFrame f, float speedKmh)
    {
        if (DamageDealtKnown) return;
        if (_crushCooldown > 0f || f.CollisionMagnitude < CollisionThreshold) return;
        if (float.IsNaN(f.OtherGap) || f.OtherGap > CrushGap || speedKmh < CrushMinSpeedKmh) return;
        _crushCooldown = CrushCooldownSeconds;
        Stats.Crushes++;
        float points = AddDestruction(CrushPoints);
        Raise(new StuntEvent(StuntEventKind.Crush, points, 1f, f.CollisionMagnitude));
    }

    private float AddDestruction(float points)
    {
        Stats.DestructionPoints += points;
        return points;
    }

    // ─── lucht ────────────────────────────────────────────────────────────

    private void TrackAir(float dt, StuntFrame f, float pitch, float roll, float yaw)
    {
        if (_noContact == 0f)
        {
            // Net los van de grond: vanaf hier tellen afstand, hoogte en draaiing.
            _takeoffPos = _prevPos;
            _airMaxZ = MathF.Max(_prevPos.Z, f.Position.Z);
            EndPose();
        }
        _noContact += dt;
        _airPitch += pitch;
        _airRoll += roll;
        _airYaw += yaw;
        _airMaxZ = MathF.Max(_airMaxZ, f.Position.Z);

        if (!_inAir && _noContact >= AirDebounceSeconds && _accelZ < FreeFallAccel)
            _inAir = true;

        if (_inAir)
        {
            // Gedragen zonder wielen: op het dak of de zijkant neergekomen.
            _supported = _accelZ > SupportedAccel && MathF.Abs(f.Velocity.Z) < 1.5f ? _supported + dt : 0f;
            if (_supported >= SupportedSeconds)
            {
                Land(f, Normalize(f.Up, _prevUp), onWheels: false);
                _inAir = false;
                // Blijft hij zo liggen, dan is dat geen nieuwe sprong: pas weer na wielcontact.
                _noContact = float.PositiveInfinity;
            }
        }
    }

    private readonly record struct JumpResult(
        float Air, float Height, float Distance, int Backflips, int Frontflips, int Rolls, int Spins, bool Big, float Points);

    private void Land(StuntFrame f, Vector3 up, bool onWheels)
    {
        float air = float.IsInfinity(_noContact) ? 0f : _noContact;
        int backflips = 0, frontflips = 0;
        int flips = (int)((MathF.Abs(_airPitch) + FlipToleranceDeg) / 360f);
        if (_airPitch > 0) backflips = flips; else frontflips = flips;
        int rolls = (int)((MathF.Abs(_airRoll) + FlipToleranceDeg) / 360f);
        int spins = (int)((MathF.Abs(_airYaw) + AirSpinToleranceDeg) / 360f);
        bool tricks = flips + rolls + spins > 0;
        if (air < MinAirSeconds && !tricks) return;

        if (!onWheels)
        {
            CrashLanding(air);
            return;
        }

        float height = MathF.Max(0f, _airMaxZ - _takeoffPos.Z);
        var flat = new Vector2(f.Position.X - _takeoffPos.X, f.Position.Y - _takeoffPos.Y);
        float distance = flat.Length();
        bool big = air >= BigAirSeconds || height >= BigAirHeight;
        float points = AirPointsPerSecond * air + HeightPointsPerMeter * height + DistancePointsPerMeter * distance
                       + backflips * BackflipPoints + frontflips * FrontflipPoints
                       + rolls * BarrelRollPoints + spins * AirSpinPoints;
        var jump = new JumpResult(air, height, distance, backflips, frontflips, rolls, spins, big, points);

        if (up.Z >= UprightUpZ)
        {
            AwardJump(jump);
            return;
        }
        // Scheef op de wielen neergekomen: pas als hij weer rechtop staat telt de sprong (en
        // is het een save); gaat hij om, dan is het een crash.
        _pendingJump = jump;
        _nearRoll = true;
        _nearRollTime = 0f;
    }

    private JumpResult? _pendingJump;

    private void AwardJump(JumpResult j)
    {
        Stats.Jumps++;
        if (j.Big) Stats.BigAirs++;
        Stats.Backflips += j.Backflips;
        Stats.Frontflips += j.Frontflips;
        Stats.BarrelRolls += j.Rolls;
        Stats.AirSpins += j.Spins;
        Stats.LongestAirSeconds = MathF.Max(Stats.LongestAirSeconds, j.Air);
        Stats.HighestAirMeters = MathF.Max(Stats.HighestAirMeters, j.Height);
        Stats.LongestJumpMeters = MathF.Max(Stats.LongestJumpMeters, j.Distance);

        // Eén gebeurtenis per sprong, met de opvallendste stunt als kop.
        var (kind, value) = j.Frontflips > 0 ? (StuntEventKind.Frontflip, j.Frontflips)
            : j.Backflips > 0 ? (StuntEventKind.Backflip, j.Backflips)
            : j.Rolls > 0 ? (StuntEventKind.BarrelRoll, j.Rolls)
            : j.Spins > 0 ? (StuntEventKind.AirSpin, j.Spins)
            : j.Big ? (StuntEventKind.BigAir, 0)
            : (StuntEventKind.Jump, 0);
        AddTrick(kind, j.Points, value > 0 ? value : j.Air);
    }

    private void CrashLanding(float air)
    {
        _pendingJump = null;
        Stats.CrashLandings++;
        Raise(new StuntEvent(StuntEventKind.CrashLanding, 0f, ComboMultiplier, air));
        if (_comboActive) LoseCombo();
    }

    private void ClearAir()
    {
        _noContact = 0f;
        _inAir = false;
        _supported = 0f;
        _airPitch = _airRoll = _airYaw = 0f;
    }

    // ─── grond ────────────────────────────────────────────────────────────

    private static Pose PoseOf(int c)
    {
        const int front = StuntFrame.FrontLeft | StuntFrame.FrontRight;
        const int rear = StuntFrame.RearLeft | StuntFrame.RearRight;
        const int left = StuntFrame.FrontLeft | StuntFrame.RearLeft;
        const int right = StuntFrame.FrontRight | StuntFrame.RearRight;
        if ((c & front) == 0 && (c & rear) == rear) return Pose.Wheelie;
        if ((c & rear) == 0 && (c & front) == front) return Pose.NoseWheelie;
        if (((c & left) == 0 && (c & right) == right) || ((c & right) == 0 && (c & left) == left)) return Pose.TwoWheels;
        return Pose.None;
    }

    private void TrackPose(float dt, int contact, float speedKmh)
    {
        var pose = speedKmh >= PoseMinSpeedKmh ? PoseOf(contact) : Pose.None;
        if (pose != Pose.None)
        {
            if (pose != _pose)
            {
                EndPose();
                _pose = pose;
            }
            _poseTime += dt;
            _poseGap = 0f;
            _comboGap = 0f; // een lopende stunt houdt de combo open
        }
        else if (_pose != Pose.None)
        {
            _poseGap += dt;
            if (_poseGap >= PoseGraceSeconds) EndPose();
        }
    }

    private void EndPose()
    {
        var pose = _pose;
        float time = _poseTime;
        _pose = Pose.None;
        _poseTime = _poseGap = 0f;
        if (pose == Pose.None || time < PoseMinSeconds) return;
        switch (pose)
        {
            case Pose.Wheelie:
                Stats.Wheelies++;
                AddTrick(StuntEventKind.Wheelie, WheeliePointsPerSecond * time, time);
                break;
            case Pose.NoseWheelie:
                Stats.NoseWheelies++;
                AddTrick(StuntEventKind.NoseWheelie, NoseWheeliePointsPerSecond * time, time);
                break;
            case Pose.TwoWheels:
                Stats.TwoWheels++;
                AddTrick(StuntEventKind.TwoWheels, TwoWheelsPointsPerSecond * time, time);
                break;
        }
        Stats.LongestPoseSeconds = MathF.Max(Stats.LongestPoseSeconds, time);
    }

    private void TrackDonut(float dt, int contact, float speedKmh, float yawDeg)
    {
        float rate = yawDeg / dt;
        bool grounded = BitCount(contact) >= 3;
        if (grounded && speedKmh >= DonutMinSpeedKmh && MathF.Abs(rate) >= DonutMinYawRateDeg)
        {
            if (_donutYaw != 0f && MathF.Sign(yawDeg) != MathF.Sign(_donutYaw)) _donutYaw = 0f;
            _donutYaw += yawDeg;
            _donutDrop = 0f;
            while (MathF.Abs(_donutYaw) >= 360f)
            {
                _donutYaw -= 360f * MathF.Sign(_donutYaw);
                Stats.Donuts++;
                AddTrick(StuntEventKind.Donut, DonutPoints, Stats.Donuts);
            }
        }
        else if (MathF.Abs(rate) < DonutDropYawRateDeg || !grounded)
        {
            _donutDrop += dt;
            if (_donutDrop >= 0.5f) _donutYaw = 0f;
        }
    }

    private void TrackSave(int contact, float tiltDeg)
    {
        if (tiltDeg >= SaveTiltDeg && !_rolledOver)
        {
            _nearRoll = true;
            _nearRollTime = 0f;
            return;
        }
        if (!_nearRoll) return;
        if (tiltDeg <= SaveRecoverTiltDeg && BitCount(contact) >= 3)
        {
            _nearRoll = false;
            if (_pendingJump is { } jump)
            {
                _pendingJump = null;
                AwardJump(jump);
            }
            Stats.Saves++;
            AddTrick(StuntEventKind.Save, SavePoints, Stats.Saves);
        }
    }

    private void TrackTilt(float dt, float tiltDeg, StuntFrame f)
    {
        if (_nearRoll)
        {
            _nearRollTime += dt;
            if (_nearRollTime > SaveWindowSeconds || _rolledOver)
            {
                _nearRoll = false;
                // Niet op tijd rechtop gekomen na een scheve landing: toch een crash.
                if (_pendingJump is { } jump) CrashLanding(jump.Air);
            }
        }
        if (tiltDeg >= RolloverTiltDeg && !_inAir)
        {
            _overTime += dt;
            _uprightTime = 0f;
            if (!_rolledOver && _overTime >= RolloverHoldSeconds)
            {
                _rolledOver = true;
                _nearRoll = false;
                if (_pendingJump is { } jump) CrashLanding(jump.Air);
                Stats.Rollovers++;
                float points = AddDestruction(RolloverPoints);
                Raise(new StuntEvent(StuntEventKind.Rollover, points, ComboMultiplier, Stats.Rollovers));
                EndPose();
                if (_comboActive) LoseCombo();
            }
        }
        else
        {
            _overTime = 0f;
            if (tiltDeg < 45f)
            {
                _uprightTime += dt;
                if (_uprightTime >= 1f) _rolledOver = false;
            }
            else
            {
                _uprightTime = 0f;
            }
        }
    }

    // ─── combo ────────────────────────────────────────────────────────────

    private void AddTrick(StuntEventKind kind, float points, float value)
    {
        if (!_comboActive)
        {
            _comboActive = true;
            ComboPoints = 0f;
            ComboTricks = 0;
            ComboMultiplier = 1f;
        }
        float multiplier = ComboMultiplier;
        float scored = points * multiplier;
        ComboPoints += scored;
        ComboTricks++;
        ComboMultiplier = MathF.Min(MaxComboMultiplier, 1f + ComboStep * ComboTricks);
        _comboGap = 0f;
        Stats.Tricks++;
        Raise(new StuntEvent(kind, scored, multiplier, value));
    }

    private void BankCombo()
    {
        float points = ComboPoints;
        int tricks = ComboTricks;
        Stats.StylePoints += points;
        Stats.CombosBanked++;
        bool best = points > Stats.BestComboPoints;
        if (best) Stats.BestComboPoints = points;
        Raise(new StuntEvent(StuntEventKind.ComboBanked, points, ComboMultiplier, tricks));
        if (best && Stats.CombosBanked > 1)
            Raise(new StuntEvent(StuntEventKind.NewBestCombo, points, ComboMultiplier, tricks));
        ClearCombo();
    }

    private void LoseCombo()
    {
        Stats.CombosLost++;
        Stats.StylePointsLost += ComboPoints;
        Raise(new StuntEvent(StuntEventKind.ComboLost, ComboPoints, ComboMultiplier, ComboTricks));
        ClearCombo();
    }

    private void ClearCombo()
    {
        _comboActive = false;
        _comboGap = 0f;
        ComboPoints = 0f;
        ComboTricks = 0;
        ComboMultiplier = 1f;
    }

    // ─── hulp ─────────────────────────────────────────────────────────────

    private void ResetMotion()
    {
        ClearAir();
        _pose = Pose.None;
        _poseTime = _poseGap = 0f;
        _donutYaw = _donutDrop = 0f;
        _nearRoll = false;
        _nearRollTime = _overTime = _uprightTime = 0f;
        _rolledOver = false;
        _pendingJump = null;
        _accelZ = 0f;
    }

    private void Remember(StuntFrame f)
    {
        _hasPrev = true;
        _prevSimTime = f.SimTime;
        _prevPos = f.Position;
        _prevVel = f.Velocity;
        _prevFwd = Normalize(f.Forward, new Vector3(0, 1, 0));
        _prevUp = Normalize(f.Up, new Vector3(0, 0, 1));
        _prevRight = Normalize(Vector3.Cross(_prevFwd, _prevUp), new Vector3(1, 0, 0));
    }

    private static Vector3 Normalize(Vector3 v, Vector3 fallback)
    {
        float len = v.Length();
        return len > 0.5f ? v / len : fallback;
    }

    private static int BitCount(int v) => System.Numerics.BitOperations.PopCount((uint)v);

    /// <summary>
    /// De draaiing van de ene oriëntatie naar de volgende, als vector in graden (as × hoek).
    /// Exact, niet alleen voor kleine hoeken: sin θ · as = ½ Σ oud × nieuw, cos θ = (spoor − 1)/2.
    /// </summary>
    public static Vector3 RotationDeg(Vector3 r0, Vector3 f0, Vector3 u0, Vector3 r1, Vector3 f1, Vector3 u1)
    {
        var w = (Vector3.Cross(r0, r1) + Vector3.Cross(f0, f1) + Vector3.Cross(u0, u1)) * 0.5f;
        float sin = w.Length();
        float cos = (Vector3.Dot(r0, r1) + Vector3.Dot(f0, f1) + Vector3.Dot(u0, u1) - 1f) * 0.5f;
        if (sin < 1e-6f) return Vector3.Zero;
        float angle = MathF.Atan2(sin, Math.Clamp(cos, -1f, 1f)) * 180f / MathF.PI;
        return w / sin * angle;
    }

    private void Raise(StuntEvent e) => Event?.Invoke(this, e);
}

public enum StuntEventKind
{
    /// <summary>Gewone sprong, schoon geland. Value = luchttijd (s).</summary>
    Jump,
    /// <summary>Lang of hoog in de lucht. Value = luchttijd (s).</summary>
    BigAir,
    /// <summary>Value = aantal flips achterover.</summary>
    Backflip,
    /// <summary>Value = aantal flips voorover.</summary>
    Frontflip,
    /// <summary>Value = aantal rolls om de lengteas.</summary>
    BarrelRoll,
    /// <summary>360 in de lucht. Value = aantal.</summary>
    AirSpin,
    /// <summary>Value = duur (s).</summary>
    Wheelie,
    /// <summary>Value = duur (s).</summary>
    NoseWheelie,
    /// <summary>Op twee wielen aan één kant. Value = duur (s).</summary>
    TwoWheels,
    /// <summary>Value = aantal deze run.</summary>
    Donut,
    /// <summary>Bijna om en toch weer op vier wielen. Value = aantal deze run.</summary>
    Save,
    /// <summary>Combo bijgeschreven. Points = de combo, Value = aantal stunts.</summary>
    ComboBanked,
    NewBestCombo,
    /// <summary>Combo kwijt. Points = wat er verloren ging.</summary>
    ComboLost,
    /// <summary>Op het dak of de zijkant neergekomen. Value = luchttijd (s).</summary>
    CrashLanding,
    /// <summary>Over de kop en blijven liggen. Value = aantal deze run.</summary>
    Rollover,
    /// <summary>Plaatwerk eraf. Value = aantal, Text = naam van het onderdeel.</summary>
    PartLost,
    /// <summary>
    /// Een andere auto flink geraakt. Value = de schade van die aanrijding: bij de ander (PCB6), of zonder PCB6 de klap
    /// in onze eigen truck.
    /// </summary>
    Crush,
    /// <summary>Een andere auto total loss gereden (PCB6). Points = de hele aanrijding, Value = de schade bij de ander.</summary>
    Wreck,
}

/// <param name="Points">Punten van deze gebeurtenis (bij stunts al maal de vermenigvuldiger).</param>
/// <param name="Multiplier">Vermenigvuldiger waarmee de stunt telde.</param>
public readonly record struct StuntEvent(StuntEventKind Kind, float Points, float Multiplier, float Value = 0,
                                         string? Text = null);

/// <summary>Statistieken van één destructie-run.</summary>
public sealed class DestructionRunStats
{
    public float DestructionPoints { get; set; }
    public float StylePoints { get; set; }
    public float TotalPoints => DestructionPoints + StylePoints;
    public float StylePointsLost { get; set; }
    public float BestComboPoints { get; set; }
    public int CombosBanked { get; set; }
    public int CombosLost { get; set; }
    public int Tricks { get; set; }
    public int Jumps { get; set; }
    public int BigAirs { get; set; }
    public int Backflips { get; set; }
    public int Frontflips { get; set; }
    public int BarrelRolls { get; set; }
    public int AirSpins { get; set; }
    public int Wheelies { get; set; }
    public int NoseWheelies { get; set; }
    public int TwoWheels { get; set; }
    public int Donuts { get; set; }
    public int Saves { get; set; }
    public int CrashLandings { get; set; }
    public int Rollovers { get; set; }
    public int PartsLost { get; set; }
    /// <summary>Aanrijdingen waarbij een andere auto flink schade opliep (of, zonder PCB6, platgereden).</summary>
    public int Crushes { get; set; }
    /// <summary>Schade die andere auto's door jou opliepen (BeamNG-eenheid, PCB6).</summary>
    public float DamageDealt { get; set; }
    public int CarsWrecked { get; set; }
    public float LongestAirSeconds { get; set; }
    public float HighestAirMeters { get; set; }
    public float LongestJumpMeters { get; set; }
    public float LongestPoseSeconds { get; set; }
    public float MaxDestruction { get; set; }
    public float MaxSpeedKmh { get; set; }
    public float Seconds { get; set; }

    public void Clear()
    {
        DestructionPoints = StylePoints = StylePointsLost = BestComboPoints = 0;
        CombosBanked = CombosLost = Tricks = Jumps = BigAirs = Backflips = Frontflips = BarrelRolls = AirSpins = 0;
        Wheelies = NoseWheelies = TwoWheels = Donuts = Saves = CrashLandings = Rollovers = PartsLost = Crushes = 0;
        DamageDealt = 0;
        CarsWrecked = 0;
        LongestAirSeconds = HighestAirMeters = LongestJumpMeters = LongestPoseSeconds = MaxDestruction = 0;
        MaxSpeedKmh = Seconds = 0;
    }
}
