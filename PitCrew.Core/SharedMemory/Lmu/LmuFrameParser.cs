using System.Runtime.InteropServices;
using System.Text;
using PitCrewSharp.Core.Models;

using L = PitCrewSharp.Core.SharedMemory.Lmu.LmuLayout;

namespace PitCrewSharp.Core.SharedMemory.Lmu;

/// <summary>
/// Zet een kopie van LMU_Data om naar TelemetryData, in de vorm en eenheden van
/// AMS2. De rest van PitCrew (coaches, HUD, sync, delta) kent maar één taal; elke
/// uitzondering per game die daar zou moeten komen, lost deze klasse hier op.
///
/// Omrekeningen die niet vanzelf spreken (vastgesteld met echte AMS2-telemetrie uit
/// de lokale database, niet uit headercommentaar - dat klopt bij AMS2 niet altijd):
///  - Lokale assen: rF2 en AMS2 gebruiken allebei +x links, +y omhoog, +z achteruit.
///    Snelheid en versnelling gaan dus ongewijzigd door.
///  - Draaisnelheid: rF2 telt gieren naar rechts positief, AMS2 negatief. Omdraaien.
///  - Bandenslijtage: rF2 mWear is 1,0 op een nieuwe band, AMS2 0,0. Dus 1 - mWear.
///  - Rijhoogte: rF2 in meters, AMS2 in centimeters.
///  - Remverdeling: rF2 geeft het aandeel achter, en de AMS2-waarde blijkt in de
///    praktijk ook dat aandeel (0,36-0,43) - ongewijzigd door.
///  - Temperaturen: banden-zones in rF2 in Kelvin, AMS2 toont ze in Celsius; de
///    "tread/layer/carcass"-waarden houdt AMS2 wél in Kelvin. Als bandentemperatuur
///    nemen we de kern (mTireInnerLayerTemperature), niet het oppervlak: dat is wat
///    LMU zelf in het bandenscherm toont. Zie de uitleg bij het wiel hieronder.
///  - Tijden: niet gezet is in AMS2 -1.
/// </summary>
internal sealed class LmuFrameParser
{
    private const double KelvinOffset = 273.15;

    private uint _sequence;
    private double _lastElapsed = double.NaN;
    private long _lastFlagRaw = -1;   // the local-yellow bytes of the last frame (LmuFlagRaw)
    private double _lastScoringET = double.NaN;
    private bool _optionsLocationSeen;

    /// <summary>True als dit frame nieuwe gegevens had ten opzichte van het vorige.</summary>
    public bool Advanced { get; private set; }

    public int GameVersion { get; private set; }

    public void Reset()
    {
        _sequence = 0;
        _lastElapsed = double.NaN;
        _lastScoringET = double.NaN;
        _optionsLocationSeen = false;
        Advanced = false;
    }

    public TelemetryData Parse(ReadOnlySpan<byte> map)
    {
        if (map.Length < L.MapSize) throw new InvalidDataException("LMU snapshot is shorter than the verified SDK layout");
        int si = L.Root.Scoring + L.ScoringBlock.ScoringInfo;
        int tb = L.Root.Telemetry;

        GameVersion = I32(map, L.Root.Generic + L.Generic.GameVersion);
        int optionsLocation = map[L.Root.Generic + L.Generic.OptionsLocation];
        if (optionsLocation != 0) _optionsLocationSeen = true;

        string trackName = Str(map, si + L.ScoringInfo.TrackName, 64);
        int numVehicles = I32(map, si + L.ScoringInfo.NumVehicles);
        if (numVehicles is < 0 or > L.MaxVehicles) throw new InvalidDataException("LMU scoring vehicle count outside the verified array");
        int session = I32(map, si + L.ScoringInfo.Session);
        int gamePhase = map[si + L.ScoringInfo.GamePhase];
        bool inRealtime = map[si + L.ScoringInfo.InRealtime] != 0;
        double scoringET = D(map, si + L.ScoringInfo.CurrentET);

        bool playerHasVehicle = map[tb + L.TelemetryBlock.PlayerHasVehicle] != 0;
        if (map[tb + L.TelemetryBlock.ActiveVehicles] > L.MaxVehicles)
            throw new InvalidDataException("LMU telemetry vehicle count outside the verified array");
        int playerTelemIdx = map[tb + L.TelemetryBlock.PlayerVehicleIdx];
        if (playerHasVehicle && playerTelemIdx >= L.MaxVehicles)
            throw new InvalidDataException("LMU player telemetry index outside the verified array");
        int t = tb + L.TelemetryBlock.TelemInfo + playerTelemIdx * L.Telem.Size;
        bool hasTelem = playerHasVehicle && playerTelemIdx < L.MaxVehicles;
        int telemId = hasTelem ? I32(map, t + L.Telem.ID) : -1;

        // Never combine a scoring player with telemetry from a different vehicle during loading.
        int scoringPlayer = -1, matchingTelem = -1;
        for (int i = 0; i < numVehicles; i++)
        {
            int vo = VehicleOffset(i);
            if (map[vo + L.Vehicle.IsPlayer] != 0)
            {
                if (scoringPlayer >= 0) throw new InvalidDataException("LMU scoring contains multiple player records");
                scoringPlayer = vo;
            }
            if (hasTelem && I32(map, vo + L.Vehicle.ID) == telemId)
            {
                if (matchingTelem >= 0) throw new InvalidDataException("LMU scoring contains duplicate player vehicle IDs");
                matchingTelem = vo;
            }
        }
        bool replay = scoringPlayer >= 0 ? (sbyte)map[scoringPlayer + L.Vehicle.Control] == 3
            : matchingTelem >= 0 && (sbyte)map[matchingTelem + L.Vehicle.Control] == 3;
        // A saved spectator replay can contain a scoring field without a player telemetry slot. Only an explicit replay
        // control on every scored car establishes replay in that case; absent telemetry alone is also normal in a garage.
        if (matchingTelem < 0 && scoringPlayer < 0 && numVehicles > 0)
        {
            replay = true;
            for (int i = 0; i < numVehicles; i++)
                if ((sbyte)map[VehicleOffset(i) + L.Vehicle.Control] != 3) { replay = false; break; }
        }
        if (hasTelem && (replay && matchingTelem < 0 || scoringPlayer >= 0 && I32(map, scoringPlayer + L.Vehicle.ID) != telemId))
        {
            if (!replay)
                throw new InvalidDataException("LMU scoring and telemetry player IDs differ during transition");
            // Explicit replay scoring remains usable when a camera transition points the telemetry slot at another car.
            // Discard that entire physics block instead of mixing identities or dropping Fred's coherent scoring field.
            hasTelem = false;
        }
        int v = hasTelem ? matchingTelem : scoringPlayer;

        double elapsed = hasTelem ? D(map, t + L.Telem.ElapsedTime) : scoringET;
        Advanced = elapsed != _lastElapsed || scoringET != _lastScoringET;
        if (Advanced) _sequence++;
        _lastElapsed = elapsed;
        _lastScoringET = scoringET;

        var data = new TelemetryData
        {
            Timestamp = DateTime.UtcNow,
            Version = (uint)Math.Max(GameVersion, 0),
            // FFBTorque in the generic block: the force feedback LMU sends, scale unproven (TelemetryData.SteeringForceRaw)
            SteeringForceRaw = MemoryMarshal.Read<float>(map.Slice(L.Root.Generic + L.Generic.FFBTorque, 4)),
            SequenceNumber = _sequence,
            TrackName = trackName,
            TranslatedTrackName = trackName,
            TrackLength = (float)D(map, si + L.ScoringInfo.LapDist),
            NumParticipants = numVehicles,
            NumSectors = 3,
            PlayerName = Str(map, si + L.ScoringInfo.PlayerName, 32),
            SessionState = MapSession(session, gamePhase),
            SessionTimeRemaining = F(map, si + L.ScoringInfo.SessionTimeRemaining),
            SessionDuration = (float)D(map, si + L.ScoringInfo.EndET),
            LapsInEvent = MapMaxLaps(I32(map, si + L.ScoringInfo.MaxLaps)),
            YellowFlagState = MapYellow((sbyte)map[si + L.ScoringInfo.YellowFlagState]),
            AmbientTemp = (float)D(map, si + L.ScoringInfo.AmbientTemp),
            TrackTemp = (float)D(map, si + L.ScoringInfo.TrackTemp),
            RainDensity = (float)D(map, si + L.ScoringInfo.Raining),
            CloudBrightness = (float)(1.0 - D(map, si + L.ScoringInfo.DarkCloud)),
        };

        var wind = Vec(map, si + L.ScoringInfo.Wind);
        data.WindSpeed = MathF.Sqrt(wind[0] * wind[0] + wind[1] * wind[1] + wind[2] * wind[2]);
        if (data.WindSpeed > 0.01f)
        {
            data.WindDirectionX = wind[0] / data.WindSpeed;
            data.WindDirectionY = wind[2] / data.WindSpeed;
        }

        data.GameState = MapGameState(trackName, numVehicles, inRealtime, optionsLocation, gamePhase,
            hasTelem, v >= 0 ? (sbyte)map[v + L.Vehicle.Control] : (sbyte)-1,
            v >= 0 ? (sbyte)map[v + L.Vehicle.FinishStatus] : (sbyte)0, replay);

        data.Participants = ReadParticipants(map, numVehicles, out float worldBest, hasTelem ? elapsed : double.NaN, scoringET);
        data.WorldBestLapTime = worldBest;
        // Multiplayer: the server, hashed, for the shared voice room (mGameMode 2 = client, 3 = server and client).
        data.OnlineLobbyId = OnlineLobby.ForLmu(map[si + L.ScoringInfo.GameMode],
            MemoryMarshal.Read<ushort>(map.Slice(si + L.ScoringInfo.ServerPort, 2)),
            MemoryMarshal.Read<uint>(map.Slice(si + L.ScoringInfo.ServerPublicIP, 4)),
            Str(map, si + L.ScoringInfo.ServerName, 32));

        if (v >= 0) FillFromScoring(map, v, data, gamePhase, si);
        if (hasTelem) FillFromTelemetry(map, t, data);
        data.Replay = new ReplayTelemetry
        {
            Active = replay, FieldAvailable = data.Participants.Length > 0,
            WeatherAvailable = true,
            // LMU's scoring/simulation elapsed time is not documented as the replay cursor. Picture motion supplies a
            // safe fallback clock. Nor does this SDK identify the viewed camera: player telemetry is not a focus contract.
            VehicleTelemetryAvailable = !replay && hasTelem,
            InputsAvailable = !replay && hasTelem,
            WheelTelemetryAvailable = !replay && hasTelem,
            RaceClockAvailable = false,
        };
        data.TrackLimits = ReadTrackLimitObservations(map, si, v, hasTelem ? t : -1, data);
        // The local yellows as LMU gives them, for the log only, on the frame they change (see TelemetryData.LmuFlagRaw)
        long flagRaw = map[si + L.ScoringInfo.SectorFlag] | (long)map[si + L.ScoringInfo.SectorFlag + 1] << 8
                       | (long)map[si + L.ScoringInfo.SectorFlag + 2] << 16 | (long)map[si + L.ScoringInfo.YellowFlagState] << 24
                       | (long)gamePhase << 32 | (v >= 0 ? (long)map[v + L.Vehicle.Sector] << 40 | (long)map[v + L.Vehicle.IndividualPhase] << 48
                                                             | (long)map[v + L.Vehicle.Flag] << 56 : 0);
        if (flagRaw != _lastFlagRaw)
        {
            _lastFlagRaw = flagRaw;
            data.LmuFlagRaw = $"sectors {(sbyte)map[si + L.ScoringInfo.SectorFlag]},{(sbyte)map[si + L.ScoringInfo.SectorFlag + 1]},"
                + $"{(sbyte)map[si + L.ScoringInfo.SectorFlag + 2]}, yellow state {(sbyte)map[si + L.ScoringInfo.YellowFlagState]}, "
                + $"phase {gamePhase}" + (v >= 0 ? $", player sector {map[v + L.Vehicle.Sector]}, own phase {map[v + L.Vehicle.IndividualPhase]}, "
                + $"flag {map[v + L.Vehicle.Flag]}" : "");
        }

        return data;
    }

    private static readonly (string Name, int Offset)[] WheelRawDoubles =
    [
        ("mSuspensionDeflection", L.Wheel.SuspensionDeflection), ("mRideHeight", L.Wheel.RideHeight),
        ("mSuspForce", L.Wheel.SuspForce), ("mBrakePressure", L.Wheel.BrakePressure),
        ("mLateralPatchVel", L.Wheel.LateralPatchVel), ("mLongitudinalPatchVel", L.Wheel.LongitudinalPatchVel),
        ("mLateralGroundVel", L.Wheel.LateralGroundVel), ("mLongitudinalGroundVel", L.Wheel.LongitudinalGroundVel),
        ("mCamber", L.Wheel.Camber), ("mLateralForce", L.Wheel.LateralForce),
        ("mLongitudinalForce", L.Wheel.LongitudinalForce), ("mTireLoad", L.Wheel.TireLoad),
        ("mGripFract", L.Wheel.GripFract), ("mVerticalTireDeflection", L.Wheel.VerticalTireDeflection),
        ("mWheelYLocation", L.Wheel.WheelYLocation), ("mToe", L.Wheel.Toe),
    ];

    private TrackLimitTelemetry ReadTrackLimitObservations(ReadOnlySpan<byte> m, int si, int v, int t, TelemetryData data)
    {
        int penaltyScale = m[si + L.ScoringInfo.TrackLimitsStepsPerPenalty];
        int pointScale = m[si + L.ScoringInfo.TrackLimitsStepsPerPoint];
        var result = new TrackLimitTelemetry
        {
            Source = "LMU_Data SDK", SourceVersion = GameVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ObservedAtUtc = data.Timestamp,
            SourceTimeSeconds = Finite(D(m, t >= 0 ? t + L.Telem.ElapsedTime : si + L.ScoringInfo.CurrentET)),
            // The adapter's sequence is local; the inspected SDK exposes no native frame sequence here.
            TrackId = data.TrackName,
            StepsPerPenalty = penaltyScale > 0 ? penaltyScale : null,
            StepsPerPoint = pointScale > 0 ? pointScale : null,
        };
        AddRaw(result.Channels, "ScoringInfoV01.mCurrentET", D(m, si + L.ScoringInfo.CurrentET));
        result.Channels["ScoringInfoV01.mTrackLimitsStepsPerPenalty"] = penaltyScale;
        result.Channels["ScoringInfoV01.mTrackLimitsStepsPerPoint"] = pointScale;
        result.Channels["ScoringInfoV01.mSession"] = I32(m, si + L.ScoringInfo.Session);
        result.Channels["ScoringInfoV01.mGamePhase"] = m[si + L.ScoringInfo.GamePhase];
        result.Channels["ScoringInfoV01.mInRealtime"] = m[si + L.ScoringInfo.InRealtime];
        result.Channels["SharedMemoryTelemetryData.activeVehicles"] = m[L.Root.Telemetry + L.TelemetryBlock.ActiveVehicles];
        result.Channels["SharedMemoryTelemetryData.playerHasVehicle"] = m[L.Root.Telemetry + L.TelemetryBlock.PlayerHasVehicle];
        if (v >= 0)
        {
            result.PathLateralM = Finite(D(m, v + L.Vehicle.PathLateral));
            result.TrackEdgeM = Finite(D(m, v + L.Vehicle.TrackEdge)); // Approximate, same-side path reference; never a legal boundary.
            int penalties = MemoryMarshal.Read<short>(m.Slice(v + L.Vehicle.NumPenalties, 2));
            result.NumPenalties = penalties >= 0 ? penalties : null;
            result.Channels["VehicleScoringInfoV01.mNumPenalties"] = penalties;
            result.Channels["VehicleScoringInfoV01.mID"] = I32(m, v + L.Vehicle.ID);
            result.Channels["VehicleScoringInfoV01.mCountLapFlag"] = m[v + L.Vehicle.CountLapFlag];
            result.Channels["VehicleScoringInfoV01.mControl"] = (sbyte)m[v + L.Vehicle.Control];
        }
        if (t < 0) return result;
        result.LapValid = m[t + L.Telem.LapInvalidated] == 0;
        result.LimitSteps = m[t + L.Telem.TrackLimitsSteps];
        result.Channels["TelemInfoV01.mID"] = I32(m, t + L.Telem.ID);
        result.Channels["TelemInfoV01.mTCSlip"] = m[t + L.Telem.TCSlip];
        result.Channels["TelemInfoV01.mTCCut"] = m[t + L.Telem.TCCut];
        AddRaw(result.Channels, "TelemInfoV01.mRegen", F(m, t + L.Telem.Regen));
        AddRaw(result.Channels, "TelemInfoV01.mSoC", F(m, t + L.Telem.SoC));
        AddRaw(result.Channels, "TelemInfoV01.mVirtualEnergy", F(m, t + L.Telem.VirtualEnergy));
        AddRaw(result.Channels, "TelemInfoV01.mDeltaBest", D(m, t + L.Telem.DeltaBest));
        result.Wheels = new WheelTrackTelemetry[4];
        for (int w = 0; w < 4; w++)
        {
            int offset = t + L.Telem.Wheel + w * L.Wheel.Size;
            int radiusCm = m[offset + L.Wheel.StaticUndeflectedRadius];
            var wheel = new WheelTrackTelemetry
            {
                SurfaceType = m[offset + L.Wheel.SurfaceType],
                SurfaceName = Str(m, offset + L.Wheel.TerrainName, 16, trim: false),
                RadiusM = radiusCm > 0 ? radiusCm / 100.0 : null,
                // No wheel-world positions, contact/validity verdict or body dimensions in this SDK.
            };
            foreach (var (name, field) in WheelRawDoubles) AddRaw(wheel.Channels, name, D(m, offset + field));
            AddRaw(wheel.Channels, "mOptimalTemp", F(m, offset + L.Wheel.OptimalTemp));
            wheel.Channels["mStaticUndeflectedRadius"] = radiusCm;
            wheel.Channels["mFlat"] = m[offset + L.Wheel.Flat];
            wheel.Channels["mDetached"] = m[offset + L.Wheel.Detached];
            result.Wheels[w] = wheel;
        }
        return result;
    }

    private static double? Finite(double value) => double.IsFinite(value) ? value : null;
    private static float Finite32(double value) => double.IsFinite(value) ? (float)value : 0f;
    private static void AddRaw(Dictionary<string, double> channels, string name, double value)
    {
        if (double.IsFinite(value)) channels[name] = value;
    }

    private static int VehicleOffset(int i) =>
        L.Root.Scoring + L.ScoringBlock.VehicleScoring + i * L.Vehicle.Size;

    // ─── speler: scoring ──────────────────────────────────────────────────

    private static void FillFromScoring(ReadOnlySpan<byte> m, int v, TelemetryData d, int gamePhase, int si)
    {
        int totalLaps = Math.Max(0, (int)MemoryMarshal.Read<short>(m.Slice(v + L.Vehicle.TotalLaps, 2)));
        int finish = (sbyte)m[v + L.Vehicle.FinishStatus];
        int sector = SectorFromScoring((sbyte)m[v + L.Vehicle.Sector]);

        d.Position = m[v + L.Vehicle.Place];
        d.LapsCompleted = totalLaps;
        d.CurrentLap = totalLaps + 1;
        d.LapDistance = (float)Math.Max(0, D(m, v + L.Vehicle.LapDist));
        d.CurrentSector = sector;
        d.CarClass = Str(m, v + L.Vehicle.VehicleClass, 32);
        d.CarName = Str(m, v + L.Vehicle.VehicleName, 64);
        if (string.IsNullOrEmpty(d.PlayerName)) d.PlayerName = Str(m, v + L.Vehicle.DriverName, 32);
        d.RaceState = MapRaceState(finish, gamePhase, d.SessionState);
        d.PitMode = MapPitMode(m, v);

        double best = D(m, v + L.Vehicle.BestLapTime);
        double last = D(m, v + L.Vehicle.LastLapTime);
        d.BestLapTime = Time(best);
        d.PersonalBestLapTime = Time(best);
        d.LastLapTime = Time(last);
        d.CurrentLapTime = Time(D(m, v + L.Vehicle.TimeIntoLap));

        // rF2 telt sectoren cumulatief (S2 = S1 + S2); AMS2 per sector.
        double curS1 = D(m, v + L.Vehicle.CurSector1), curS2 = D(m, v + L.Vehicle.CurSector2);
        double lastS1 = D(m, v + L.Vehicle.LastSector1), lastS2 = D(m, v + L.Vehicle.LastSector2);
        double bestS1 = D(m, v + L.Vehicle.BestSector1), bestS2 = D(m, v + L.Vehicle.BestSector2);
        d.Sector1Time = curS1 > 0 ? (float)curS1 : Time(lastS1);
        d.Sector2Time = curS1 > 0 && curS2 > curS1 ? (float)(curS2 - curS1)
                      : lastS1 > 0 && lastS2 > lastS1 ? (float)(lastS2 - lastS1) : -1f;
        d.Sector3Time = last > 0 && lastS2 > 0 && last > lastS2 ? (float)(last - lastS2) : -1f;
        d.FastestSector1 = d.PersonalFastestSector1 = Time(bestS1);
        d.FastestSector2 = d.PersonalFastestSector2 = bestS1 > 0 && bestS2 > bestS1 ? (float)(bestS2 - bestS1) : -1f;
        d.FastestSector3 = d.PersonalFastestSector3 = best > 0 && bestS2 > 0 && best > bestS2 ? (float)(best - bestS2) : -1f;

        d.SplitTimeAhead = Time(D(m, v + L.Vehicle.TimeBehindNext));

        // Vlag: blauw voor deze auto, anders wat er op de baan geldt.
        //
        // mSectorFlag deed eerst mee als "lokale gele vlag". In een hele race bij Spa
        // stond de HUD daardoor 22.565 van de 25.281 frames op geel: LMU vult dat veld
        // blijkbaar anders dan de header suggereert ("not sure if sector 0 is first or
        // last, so test").
        //
        // The values logged on 23 October 2026 (LmuFlags, a practice at Monza) settle it: 11 is green, 1 is a local yellow,
        // 2 and 3 only come once the session is over; index 0..2 is sector 1..3, the same as SectorFromScoring makes of mSector
        // (yellow at index 2 seconds after the player's own off in sector 3, in sector 3 while another car was stopped there).
        // So a local yellow in the sector the player is driving counts, while the session runs; the old reading took 11 for
        // yellow. Above blue: under yellow nobody passes, whoever is behind.
        int flag = m[v + L.Vehicle.Flag];
        bool localYellow = gamePhase == 5 && sector is >= 0 and <= 2 && (sbyte)m[si + L.ScoringInfo.SectorFlag + sector] == 1;
        d.HighestFlag = finish == 1 ? FlagColour.Chequered
            : gamePhase == 6 ? FlagColour.Yellow
            : localYellow ? FlagColour.Yellow
            : flag == 6 ? FlagColour.Blue
            : gamePhase == 5 ? FlagColour.Green
            : FlagColour.None;

        var vel = Vec(m, v + L.Vehicle.LocalVel);
        d.Speed = Length(vel);
        d.WorldPosition = Vec(m, v + L.Vehicle.Pos);
        d.LocalVelocity = vel;
        d.Orientation = Euler(m, v + L.Vehicle.Ori);
    }

    // ─── speler: telemetrie (nauwkeuriger en vaker bijgewerkt) ────────────

    private static void FillFromTelemetry(ReadOnlySpan<byte> m, int t, TelemetryData d)
    {
        double elapsed = D(m, t + L.Telem.ElapsedTime);
        double lapStart = D(m, t + L.Telem.LapStartET);
        if (elapsed >= lapStart && lapStart >= 0) d.CurrentLapTime = (float)(elapsed - lapStart);

        string model = Str(m, t + L.Telem.VehicleModel, 30);
        if (!string.IsNullOrEmpty(model)) d.CarName = model;
        else if (string.IsNullOrEmpty(d.CarName)) d.CarName = Str(m, t + L.Telem.VehicleName, 64);

        int sector = I32(m, t + L.Telem.CurrentSector) & 0x7FFFFFFF;
        if (sector is >= 0 and <= 2) d.CurrentSector = sector;
        d.LapInvalidated = m[t + L.Telem.LapInvalidated] != 0;

        // Beweging
        var localVel = Vec(m, t + L.Telem.LocalVel);
        var localAccel = Vec(m, t + L.Telem.LocalAccel);
        var rot = Vec(m, t + L.Telem.LocalRot);
        d.LocalVelocity = localVel;
        d.LocalAcceleration = localAccel;
        d.AngularVelocity = new[] { -rot[0], -rot[1], -rot[2] };
        d.WorldPosition = Vec(m, t + L.Telem.Pos);
        d.WorldVelocity = ToWorld(m, t + L.Telem.Ori, localVel);
        d.WorldAcceleration = ToWorld(m, t + L.Telem.Ori, localAccel);
        d.Orientation = Euler(m, t + L.Telem.Ori);
        d.Speed = Length(localVel);

        // Invoer
        d.Throttle = (float)D(m, t + L.Telem.UnfilteredThrottle);
        d.Brake = (float)D(m, t + L.Telem.UnfilteredBrake);
        d.Steering = (float)D(m, t + L.Telem.UnfilteredSteering);
        d.Clutch = (float)D(m, t + L.Telem.UnfilteredClutch);

        // Motor en auto
        double rpm = D(m, t + L.Telem.EngineRPM);
        d.RPM = (float)rpm;
        d.MaxRPM = (float)D(m, t + L.Telem.EngineMaxRPM);
        d.EngineSpeed = (float)(rpm * Math.PI / 30.0);
        d.EngineTorque = (float)D(m, t + L.Telem.EngineTorque);
        d.Gear = I32(m, t + L.Telem.Gear);
        d.NumGears = m[t + L.Telem.MaxGears];
        d.OilTemp = (float)D(m, t + L.Telem.EngineOilTemp);
        d.WaterTemp = (float)D(m, t + L.Telem.EngineWaterTemp);
        d.TurboBoostPressure = (float)D(m, t + L.Telem.TurboBoostPressure);
        d.BrakeBias = (float)D(m, t + L.Telem.RearBrakeBias);
        // Hybrid: a car without a motor gives state 0 and no charge
        int motor = m[t + L.Telem.ElectricBoostMotorState];
        d.ElectricMotorState = motor is >= 1 and <= 3 ? motor : 0;
        double charge = D(m, t + L.Telem.BatteryChargeFraction);
        d.BatteryCharge = d.ElectricMotorState != 0 && charge is >= 0 and <= 1 ? (float)charge : -1f;
        // The step counts down: step 0 is the most migration, 2.5 (the same reading as TinyPedal's brake bias widget).
        int migration = m[t + L.Telem.Migration], migrationMax = m[t + L.Telem.MigrationMax];
        d.BrakeMigration = migrationMax > 0 && migration <= migrationMax ? (1f - (float)migration / migrationMax) * 2.5f : -1f;
        int motorMap = m[t + L.Telem.MotorMap], motorMapMax = m[t + L.Telem.MotorMapMax];
        d.MotorMap = motorMapMax > 0 && motorMap <= motorMapMax ? motorMap : -1;
        d.ABSActive = m[t + L.Telem.ABSActive] != 0;
        d.AntiLockSetting = m[t + L.Telem.ABS];
        d.TractionControlSetting = m[t + L.Telem.TC];

        uint flags = 0;
        if (m[t + L.Telem.Headlights] != 0) flags |= (uint)CarFlags.Headlight;
        if (rpm > 50) flags |= (uint)CarFlags.EngineActive;
        if (m[t + L.Telem.Overheating] != 0) flags |= (uint)CarFlags.EngineWarning;
        if (m[t + L.Telem.SpeedLimiterActive] != 0) flags |= (uint)CarFlags.SpeedLimiter;
        if (d.ABSActive) flags |= (uint)CarFlags.ABS;
        if (m[t + L.Telem.TCActive] != 0) flags |= (uint)CarFlags.TCS;
        d.CarFlags = flags;

        double capacity = D(m, t + L.Telem.FuelCapacity);
        double fuel = D(m, t + L.Telem.Fuel);
        d.FuelCapacity = (float)capacity;
        d.FuelLevel = capacity > 0 ? (float)Math.Clamp(fuel / capacity, 0, 1) : 0;

        float gapAhead = F(m, t + L.Telem.TimeGapCarAhead);
        float gapBehind = F(m, t + L.Telem.TimeGapCarBehind);
        if (gapAhead > 0) d.SplitTimeAhead = gapAhead;
        d.SplitTimeBehind = gapBehind > 0 ? gapBehind : -1f;

        if (m[t + L.Telem.RearFlapActivated] != 0) d.DrsState |= DrsState.Active;
        if (m[t + L.Telem.RearFlapLegalStatus] == 2) d.DrsState |= DrsState.AvailableNow;

        int dents = 0;
        for (int i = 0; i < 8; i++) dents += m[t + L.Telem.DentSeverity + i];
        d.AeroDamage = dents / 16f;
        d.LastCollisionMagnitude = (float)D(m, t + L.Telem.LastImpactMagnitude);
        d.LastCollisionIndex = -1;

        string frontCompound = Str(m, t + L.Telem.FrontTireCompoundName, 18);
        string rearCompound = Str(m, t + L.Telem.RearTireCompoundName, 18);
        d.TyreCompound = new[] { frontCompound, frontCompound, rearCompound, rearCompound };

        // Grip per wheel (26 October 2026, for Carlo's camber and balance advice later), and the torque on the steering shaft:
        // what the force feedback is made of
        d.SteeringShaftTorque = Finite32(D(m, t + L.Telem.SteeringShaftTorque));
        d.TyreSlipAngle = new float[4];
        d.TyreLoad = new float[4];
        d.TyreCamber = new float[4];

        // Wielen, in de volgorde FL, FR, RL, RR - dezelfde als AMS2.
        for (int w = 0; w < 4; w++)
        {
            int o = t + L.Telem.Wheel + w * L.Wheel.Size;
            // Oppervlak (mTemperature) en kern (mTireInnerLayerTemperature), allebei
            // per zone: links, midden, rechts.
            double surfLeft = D(m, o + L.Wheel.Temperature);
            double surfCentre = D(m, o + L.Wheel.Temperature + 8);
            double surfRight = D(m, o + L.Wheel.Temperature + 16);
            double coreLeft = D(m, o + L.Wheel.TireInnerLayerTemperature);
            double coreCentre = D(m, o + L.Wheel.TireInnerLayerTemperature + 8);
            double coreRight = D(m, o + L.Wheel.TireInnerLayerTemperature + 16);

            // De HUD toont de kern, niet het oppervlak: dat is ook het getal dat LMU
            // zelf in het bandenscherm laat zien. Gemeten aan Andre's race op Monza
            // (sessie 36, 18-09-2026): het oppervlak liep 10 tot 20 graden achter en
            // sprong binnen een ronde van 54 naar 90 en terug naar 61, terwijl de kern
            // rustig van 66 naar 84 klom. Met het oppervlak viel LMU bovendien altijd
            // onder de koude-bandengrens van Carlo (70), met de kern zit het netjes in
            // het venster van 80 tot 105.
            d.TyreTempLeft[w] = Celsius(coreLeft);
            d.TyreTempCenter[w] = Celsius(coreCentre);
            d.TyreTempRight[w] = Celsius(coreRight);
            d.TyreTemp[w] = Celsius(coreCentre);

            // Het oppervlak gaat niet verloren: dat is het loopvlak, dat AMS2 ook in
            // Kelvin levert.
            d.TyreTreadTemp[w] = (float)((surfLeft + surfCentre + surfRight) / 3.0);
            d.TyreLayerTemp[w] = (float)((coreLeft + coreCentre + coreRight) / 3.0);
            d.TyreCarcassTemp[w] = (float)D(m, o + L.Wheel.TireCarcassTemperature);

            d.TyreWear[w] = (float)Math.Clamp(1.0 - D(m, o + L.Wheel.Wear), 0, 1);
            d.TyrePressure[w] = (float)D(m, o + L.Wheel.Pressure);
            // De header zegt Celsius, maar het spel levert Kelvin: een koude auto in de
            // garage meldde 293,15 bij 20 graden buitentemperatuur (sessie 18-09-2026).
            d.BrakeTemp[w] = Celsius(D(m, o + L.Wheel.BrakeTemp));
            d.SuspensionTravel[w] = (float)D(m, o + L.Wheel.SuspensionDeflection);
            d.RideHeight[w] = (float)(D(m, o + L.Wheel.RideHeight) * 100.0);
            d.TyreRPS[w] = (float)D(m, o + L.Wheel.Rotation);

            // The slip angle from how the wheel moves over the ground at its contact patch (across against along; rFactor's
            // forward is negative, hence the size of the second); the load in newtons; the camber from radians.
            double lateral = D(m, o + L.Wheel.LateralGroundVel), along = Math.Abs(D(m, o + L.Wheel.LongitudinalGroundVel));
            d.TyreSlipAngle[w] = along > 1 && double.IsFinite(lateral) ? (float)(Math.Atan2(lateral, along) * 180.0 / Math.PI) : 0f;
            d.TyreLoad[w] = Finite32(D(m, o + L.Wheel.TireLoad));
            d.TyreCamber[w] = Finite32(D(m, o + L.Wheel.Camber) * 180.0 / Math.PI);

            uint tyreFlags = 0;
            if (m[o + L.Wheel.Detached] == 0) tyreFlags |= (uint)TyreFlags.Attached;
            if (m[o + L.Wheel.Flat] == 0) tyreFlags |= (uint)TyreFlags.Inflated;
            if (D(m, o + L.Wheel.TireLoad) > 0) tyreFlags |= (uint)TyreFlags.IsOnGround;
            d.TyreFlags[w] = tyreFlags;
            d.Terrain[w] = Terrain(m[o + L.Wheel.SurfaceType]);
        }
    }

    /// <summary>
    /// LMU's surface under a wheel (0 dry, 1 wet, 2 grass, 3 dirt, 4 gravel, 5 rumble strip, 6 special) as the surface codes
    /// TrackSurface knows (AMS2's): without it an off was never seen in Le Mans Ultimate, only a spin ("I had multiple
    /// off-tracks, but nobody is saying anything about it", 23 October 2026).
    /// </summary>
    private static uint Terrain(byte surface) => surface switch
    {
        2 => 7,    // grass
        3 => 17,   // dirt
        4 => 8,    // gravel
        5 => 10,   // rumble strip
        _ => 0,    // road, wet or dry, and "special"
    };

    // ─── deelnemers ───────────────────────────────────────────────────────

    /// <summary>A telemetry slot this far (s) behind the player's is not this moment's: an empty slot or a car gone.</summary>
    private const double FreshTelemetrySeconds = 0.25;
    /// <summary>The scoring block is carried forward at most this long (s): its 5 Hz, and a little.</summary>
    private const double MaxScoringAge = 0.3;

    /// <summary>
    /// Where a car is now. The scoring block comes about five times a second; the player's own position comes from telemetry,
    /// every frame. At 60 m/s a car beside you was up to 12 m behind where it really was, jumping forward with each block: it
    /// slid out of the overlap and back ("Carlo is late", "the glow pulses", "it did not show the car next to me": the owner
    /// after LMU Monza, 6 November 2026, the jumps of Docs/SPOTTER.md since 23 October). So its telemetry slot when it has a
    /// fresh one, else the scoring position carried forward at its own speed to the player's moment.
    /// </summary>
    private static float[] FreshPosition(ReadOnlySpan<byte> m, int v, int? slot, double now, double scoringET)
    {
        if (slot is int t) return Vec(m, t + L.Telem.Pos);
        var position = Vec(m, v + L.Vehicle.Pos);
        double age = now - scoringET;
        if (!(age > 0 && age <= MaxScoringAge)) return position;
        var velocity = ToWorld(m, v + L.Vehicle.Ori, Vec(m, v + L.Vehicle.LocalVel));
        for (int i = 0; i < 3; i++) position[i] += (float)(velocity[i] * age);
        return position;
    }

    private static Dictionary<int, int> FreshTelemetrySlots(ReadOnlySpan<byte> m, double now)
    {
        var slots = new Dictionary<int, int>();
        if (double.IsNaN(now)) return slots;
        for (int i = 0; i < L.MaxVehicles; i++)
        {
            int t = L.Root.Telemetry + L.TelemetryBlock.TelemInfo + i * L.Telem.Size;
            double elapsed = D(m, t + L.Telem.ElapsedTime);
            if (elapsed > 0 && Math.Abs(now - elapsed) <= FreshTelemetrySeconds) slots[I32(m, t + L.Telem.ID)] = t;
        }
        return slots;
    }

    private static ParticipantData[] ReadParticipants(ReadOnlySpan<byte> m, int count, out float worldBest, double now, double scoringET)
    {
        var result = new ParticipantData[count];
        worldBest = -1f;
        var slots = FreshTelemetrySlots(m, now);
        for (int i = 0; i < count; i++)
        {
            int v = VehicleOffset(i);
            int laps = Math.Max(0, (int)MemoryMarshal.Read<short>(m.Slice(v + L.Vehicle.TotalLaps, 2)));
            double best = D(m, v + L.Vehicle.BestLapTime);
            double bestS1 = D(m, v + L.Vehicle.BestSector1), bestS2 = D(m, v + L.Vehicle.BestSector2);
            double curS1 = D(m, v + L.Vehicle.CurSector1), curS2 = D(m, v + L.Vehicle.CurSector2);
            double last = D(m, v + L.Vehicle.LastLapTime), lastS2 = D(m, v + L.Vehicle.LastSector2);
            if (best > 0 && (worldBest < 0 || best < worldBest)) worldBest = (float)best;

            result[i] = new ParticipantData
            {
                IsActive = true,
                VehicleId = I32(m, v + L.Vehicle.ID) is int id && id >= 0 ? "LMU:" + id : "",
                Name = Str(m, v + L.Vehicle.DriverName, 32),
                CarName = Str(m, v + L.Vehicle.VehicleName, 64),
                CarClass = Str(m, v + L.Vehicle.VehicleClass, 32),
                WorldPosition = FreshPosition(m, v, slots.TryGetValue(I32(m, v + L.Vehicle.ID), out int slot) ? slot : null, now, scoringET),
                CurrentLapDistance = (float)Math.Max(0, D(m, v + L.Vehicle.LapDist)),
                RacePosition = m[v + L.Vehicle.Place],
                LapsCompleted = laps,
                CurrentLap = laps + 1,
                CurrentSector = SectorFromScoring((sbyte)m[v + L.Vehicle.Sector]),
                Speed = Length(Vec(m, v + L.Vehicle.LocalVel)),
                Orientation = Euler(m, v + L.Vehicle.Ori),
                RaceState = MapRaceState((sbyte)m[v + L.Vehicle.FinishStatus], 5, SessionState.Race),
                PitMode = MapPitMode(m, v),
                FastestLapTime = Time(best),
                LastLapTime = Time(last),
                CurrentSector1Time = Time(curS1),
                CurrentSector2Time = curS1 > 0 && curS2 > curS1 ? (float)(curS2 - curS1) : -1f,
                CurrentSector3Time = last > 0 && lastS2 > 0 && last > lastS2 ? (float)(last - lastS2) : -1f,
                HighestFlag = m[v + L.Vehicle.Flag] == 6 ? (uint)FlagColour.Blue : 0u,
                LapInvalidated = m[v + L.Vehicle.CountLapFlag] != 2,
                FastestSector1Time = Time(bestS1),
                FastestSector2Time = bestS1 > 0 && bestS2 > bestS1 ? (float)(bestS2 - bestS1) : -1f,
                FastestSector3Time = best > 0 && bestS2 > 0 && best > bestS2 ? (float)(best - bestS2) : -1f,
            };
        }
        return result;
    }

    // ─── toestanden ───────────────────────────────────────────────────────

    private GameState MapGameState(string trackName, int numVehicles, bool inRealtime, int optionsLocation,
        int gamePhase, bool hasTelem, int control, int finishStatus, bool replay)
    {
        if (string.IsNullOrEmpty(trackName) || numVehicles == 0) return GameState.FrontEnd;
        // Replay is an explicit native control mode, including standalone playback outside realtime driving. Do not let
        // the garage/results heuristics hide it when mInRealtime is false or the viewed car has already finished.
        if (replay) return gamePhase == 9 ? GameState.IngamePaused : GameState.IngameReplay;
        if (!inRealtime)
        {
            // Race gereden en terug naar het scherm met de uitslag: de sessie is klaar.
            // Zonder dit bleef een LMU-sessie openstaan tot de app werd afgesloten -
            // de analyse achteraf kwam dan pas uren later, of niet.
            //   mGamePhase 8 = sessie voorbij, mFinishStatus 1/2/3 = geëindigd/DNF/DQ.
            if (gamePhase == 8 || finishStatus > 0) return GameState.FrontEnd;

            // In de garage ("monitor") loopt de sessie door: net als AMS2 in het
            // pitmenu, anders knipt PitCrew elke run op in een nieuwe sessie.
            // Het hoofdmenu herkennen we aan mOptionsLocation, maar alleen als LMU
            // dat veld aantoonbaar vult - anders zou alles "hoofdmenu" zijn.
            return _optionsLocationSeen && optionsLocation == 0 ? GameState.FrontEnd : GameState.IngameInMenuTimeTicking;
        }
        if (gamePhase == 9) return GameState.IngamePaused;
        return hasTelem ? GameState.IngamePlaying : GameState.IngameInMenuTimeTicking;
    }

    private static SessionState MapSession(int session, int gamePhase) => session switch
    {
        0 => SessionState.Test,
        >= 1 and <= 4 => SessionState.Practice,
        >= 5 and <= 8 => SessionState.Qualify,
        9 => SessionState.Practice, // warm-up
        >= 10 and <= 13 => gamePhase == 3 ? SessionState.FormationLap : SessionState.Race,
        _ => SessionState.Invalid,
    };

    private static RaceState MapRaceState(int finishStatus, int gamePhase, SessionState session) => finishStatus switch
    {
        1 => RaceState.Finished,
        2 => RaceState.DNF,
        3 => RaceState.Disqualified,
        _ => session is SessionState.Race or SessionState.FormationLap && gamePhase < 5
            ? RaceState.NotStarted
            : RaceState.Racing,
    };

    private static PitMode MapPitMode(ReadOnlySpan<byte> m, int v)
    {
        if (m[v + L.Vehicle.InGarageStall] != 0) return PitMode.InGarage;
        return m[v + L.Vehicle.PitState] switch
        {
            2 => PitMode.DrivingIntoPits,
            3 => PitMode.InPit,
            4 => PitMode.DrivingOutOfPits,
            _ => m[v + L.Vehicle.InPits] != 0 ? PitMode.DrivingIntoPits : PitMode.None,
        };
    }

    private static YellowFlagState MapYellow(sbyte state) => state switch
    {
        0 => YellowFlagState.NoFlag,
        1 => YellowFlagState.Pending,
        2 => YellowFlagState.PitsClosed,
        3 => YellowFlagState.PitLeadLap,
        4 => YellowFlagState.PitsOpen,
        5 => YellowFlagState.LastLap,
        6 => YellowFlagState.Resume,
        7 => YellowFlagState.RaceHalt,
        _ => YellowFlagState.Invalid,
    };

    // rF2 geeft een absurd hoog aantal ronden bij races op tijd.
    private static uint MapMaxLaps(int maxLaps) => maxLaps is > 0 and < 10000 ? (uint)maxLaps : 0;

    // rF2: 0 = sector 3, 1 = sector 1, 2 = sector 2. AMS2: 0, 1, 2 op volgorde.
    private static int SectorFromScoring(sbyte sector) => sector switch
    {
        1 => 0,
        2 => 1,
        0 => 2,
        _ => -1,
    };

    // ─── lezen ────────────────────────────────────────────────────────────

    private static double D(ReadOnlySpan<byte> s, int o) => MemoryMarshal.Read<double>(s.Slice(o, 8));
    private static float F(ReadOnlySpan<byte> s, int o) => MemoryMarshal.Read<float>(s.Slice(o, 4));
    private static int I32(ReadOnlySpan<byte> s, int o) => MemoryMarshal.Read<int>(s.Slice(o, 4));
    private static float Time(double seconds) => seconds > 0 ? (float)seconds : -1f;
    private static float Celsius(double kelvin) => kelvin > 0 ? (float)(kelvin - KelvinOffset) : 0f;
    private static float Length(float[] v) => MathF.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

    private static float[] Vec(ReadOnlySpan<byte> s, int o) =>
        new[] { (float)D(s, o), (float)D(s, o + 8), (float)D(s, o + 16) };

    /// <summary>Matrixrij r, kolom c van mOri (drie TelemVect3's van elk drie doubles).</summary>
    private static double Ori(ReadOnlySpan<byte> s, int o, int r, int c) => D(s, o + r * 24 + c * 8);

    private static float[] ToWorld(ReadOnlySpan<byte> s, int ori, float[] local)
    {
        var world = new float[3];
        for (int r = 0; r < 3; r++)
            world[r] = (float)(Ori(s, ori, r, 0) * local[0] + Ori(s, ori, r, 1) * local[1] + Ori(s, ori, r, 2) * local[2]);
        return world;
    }

    /// <summary>Stampen, gieren, rollen uit de oriëntatiematrix. Benadering: PitCrew
    /// gebruikt de hoeken alleen voor opslag en weergave, niet voor coaching.</summary>
    private static float[] Euler(ReadOnlySpan<byte> s, int ori)
    {
        // De rijen zetten lokale vectoren om naar wereld-X/Y/Z; kolom 2 is lokaal +z (achteruit).
        double fx = -Ori(s, ori, 0, 2), fy = -Ori(s, ori, 1, 2), fz = -Ori(s, ori, 2, 2);
        double pitch = Math.Asin(Math.Clamp(fy, -1, 1));
        double yaw = Math.Atan2(fx, fz);
        double roll = Math.Atan2(Ori(s, ori, 1, 0), Ori(s, ori, 1, 1));
        return new[] { (float)pitch, (float)yaw, (float)roll };
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    /// <summary>C-string uit een char-array. LMU schrijft UTF-8; oudere rF2-inhoud
    /// (mods, namen) kan Windows-1252 zijn. Eerst streng UTF-8, anders Latin-1.</summary>
    private static string Str(ReadOnlySpan<byte> s, int o, int max, bool trim = true)
    {
        var bytes = s.Slice(o, max);
        int len = bytes.IndexOf((byte)0);
        if (len < 0) len = max;
        bytes = bytes[..len];
        try
        {
            string value = StrictUtf8.GetString(bytes);
            return trim ? value.Trim() : value;
        }
        catch (DecoderFallbackException)
        {
            string value = Encoding.Latin1.GetString(bytes);
            return trim ? value.Trim() : value;
        }
    }
}
