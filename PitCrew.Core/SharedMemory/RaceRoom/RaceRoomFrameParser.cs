using System.Runtime.InteropServices;
using System.Text;
using PitCrewSharp.Core.Models;
using N = PitCrewSharp.Core.SharedMemory.RaceRoom.Native.Data;

namespace PitCrewSharp.Core.SharedMemory.RaceRoom;

/// <summary>
/// RaceRoom API 3.6. Native sizes/offsets come from the pinned official structures, never hand-counted bytes.
///
/// A later minor version is read too when the map describes the same layout (driver array offset and stride, checked below):
/// on 26 October 2026 the game wrote 3.6, not yet in the public headers, with the 3.5 offsets (2008, 328, 43996 bytes), and
/// refusing it on the number alone left RaceRoom without a single frame. 3.6 was published on 27 October: it fills fields 3.5
/// kept as reserved (the start per driver and for the event) and adds the player's start procedure at the end. A 3.5 game is
/// still read, without those: its reserved bytes would say "group 0, waiting".
/// </summary>
internal static class RaceRoomFrameParser
{
    internal const int VersionMajor = 3, VersionMinor = 6, OldestMinor = 5;
    internal static readonly int Size = Marshal.SizeOf<N.Shared>();
    internal static readonly int DriversOffset = (int)Marshal.OffsetOf<N.Shared>(nameof(N.Shared.NumCars));
    internal static readonly int DriverSize = Marshal.SizeOf<N.DriverData>();

    public static unsafe TelemetryData Parse(ReadOnlySpan<byte> bytes, RaceRoomNames? names = null)
    {
        if (bytes.Length < Size) throw new InvalidDataException("RaceRoom snapshot is shorter than the verified API 3.6 layout.");
        int major = BitConverter.ToInt32(bytes[..4]), minor = BitConverter.ToInt32(bytes.Slice(4, 4));
        if (major != VersionMajor || minor < OldestMinor)
            throw new InvalidDataException($"RaceRoom shared-memory API {major}.{minor} differs from verified versions 3.5 and 3.6.");
        int offset = BitConverter.ToInt32(bytes.Slice(8, 4)), stride = BitConverter.ToInt32(bytes.Slice(12, 4));
        if (offset != DriversOffset || stride != DriverSize)
            throw new InvalidDataException($"RaceRoom {major}.{minor} driver offset/size {offset}/{stride} do not match the verified {DriversOffset}/{DriverSize}.");
        int count = BitConverter.ToInt32(bytes.Slice(DriversOffset, 4));
        if (count is < 0 or > 128) throw new InvalidDataException("RaceRoom vehicle count outside the verified driver array.");
        names ??= RaceRoomNames.None;
        N.Shared native;
        fixed (byte* pointer = bytes) native = Marshal.PtrToStructure<N.Shared>((IntPtr)pointer);
        bool replay = native.GameInReplay == 1 || native.ControlType == 3 && native.GameInMenus != 1 && count > 0;
        var session = native.SessionType switch
        {
            0 => SessionState.Practice, 1 => SessionState.Qualify,
            2 when native.SessionPhase == 3 => SessionState.FormationLap,
            2 => SessionState.Race, 3 => SessionState.Practice, _ => SessionState.Invalid,
        };
        var participants = native.DriverData.Take(count).Where(d => d.Place > 0 && Text(d.DriverInfo.Name).Length > 0)
            .Select(d => new ParticipantData
            {
                IsActive = true, Name = Text(d.DriverInfo.Name), CarName = names.Car(d.DriverInfo.ModelId),
                CarClass = names.Class(d.DriverInfo.ClassId),
                VehicleId = d.DriverInfo.SlotId >= 0 ? "RR:" + d.DriverInfo.SlotId : "",
                RacePosition = d.Place, LapsCompleted = Math.Max(0, d.CompletedLaps), CurrentLap = Math.Max(0, d.CompletedLaps) + 1,
                CurrentLapDistance = Known(d.LapDistance), Speed = Known(d.CarSpeed),
                CurrentSector = d.TrackSector >= 0 ? d.TrackSector + 1 : 0,
                RaceState = Race(d.FinishStatus, native.SessionPhase), PitMode = d.InPitlane == 1 ? PitMode.InPit : PitMode.None,
                WorldPosition = Vector(d.Position), LapInvalidated = d.CurrentLapValid == 0,
                // Sector fields in this API are cumulative; do not invent a lap time by summing them.
            }).ToArray();
        string playerName = Text(native.PlayerName);
        if (playerName.Length == 0) playerName = Text(native.VehicleInfo.Name);
        bool v36 = minor >= 6;
        int me = -1;
        for (int i = 0; i < count; i++)
            if (native.DriverData[i].DriverInfo.SlotId == native.VehicleInfo.SlotId) { me = i; break; }
        int penalty = me >= 0 ? native.DriverData[me].PenaltyType : -1;
        bool timed = native.SessionLengthFormat is 0 or 2;
        bool liveCar = !replay && native.ControlType == 0;
        var data = new TelemetryData
        {
            Version = (uint)((VersionMajor << 16) | minor),
            SequenceNumber = unchecked((uint)Math.Max(0, native.Player.GameSimulationTicks)),
            GameState = replay ? native.GamePaused == 1 ? GameState.IngamePaused : GameState.IngameReplay
                : native.GameInMenus == 1 || count == 0 ? GameState.FrontEnd
                : native.GamePaused == 1 ? GameState.IngamePaused : GameState.IngamePlaying,
            SessionState = session, RaceState = Race(native.FinishStatus, native.SessionPhase),
            ViewingOtherCar = native.ControlType != 0,
            TrackName = Text(native.TrackName), TrackVariation = Text(native.LayoutName), TrackLength = Known(native.LayoutLength),
            // No car name in the API, only the model id; without a name no session is recorded (RaceRoomNames).
            PlayerName = playerName, CarName = names.Car(native.VehicleInfo.ModelId), CarClass = names.Class(native.VehicleInfo.ClassId),
            Position = Math.Max(0, native.Position), NumParticipants = participants.Length, Participants = participants,
            LapsCompleted = Math.Max(0, native.CompletedLaps), CurrentLap = Math.Max(0, native.CompletedLaps) + 1,
            LapDistance = Known(native.LapDistance), CurrentSector = native.TrackSector >= 0 ? native.TrackSector + 1 : 0,
            LapInvalidated = native.CurrentLapValid == 0, LapValidityKnown = native.CurrentLapValid >= 0,
            PreviousLapValid = native.PrevLapValid >= 0 ? native.PrevLapValid == 1 : null,
            CurrentLapTime = Time(native.LapTimeCurrentSelf), LastLapTime = Time(native.LapTimePreviousSelf),
            BestLapTime = Time(native.LapTimeBestSelf), PersonalBestLapTime = Time(native.LapTimeBestSelf),
            WorldBestLapTime = Time(native.LapTimeBestLeader), NumSectors = 3,
            SplitTimeAhead = Time(native.TimeDeltaFront), SplitTimeBehind = Time(native.TimeDeltaBehind),
            LapsInEvent = (uint)Math.Max(0, native.NumberOfLaps),
            SessionAdditionalLaps = native.SessionLengthFormat == 2 ? 1 : 0,   // time, then one more lap
            SessionDuration = Known(native.SessionTimeDuration), SessionTimeRemaining = Known(native.SessionTimeRemaining),
            Speed = Known(native.CarSpeed), RPM = Known(native.EngineRps) * (60f / (2f * MathF.PI)),
            MaxRPM = Known(native.MaxEngineRps) * (60f / (2f * MathF.PI)), Gear = Math.Max(-1, native.Gear),
            NumGears = Math.Max(0, native.NumGears), WorldPosition = Vector(native.CarCgLocation),
            Orientation = [Finite(native.CarOrientation.Pitch), Finite(native.CarOrientation.Yaw), Finite(native.CarOrientation.Roll)],
            LocalVelocity = Vector(native.Player.LocalVelocity), LocalAcceleration = Vector(native.Player.LocalAcceleration),
            // The spotter's sense of left and right comes from the direction of travel (26 October 2026: no side calls in
            // RaceRoom while the field, the faster cars and the pit calls worked)
            WorldVelocity = Vector(native.Player.Velocity),
            AngularVelocity = Vector(native.Player.LocalAngularVelocity),
            Throttle = Input(native.Throttle), Brake = Input(native.Brake), Clutch = Input(native.Clutch),
            Steering = float.IsFinite(native.SteerInputRaw) && native.SteerInputRaw is >= -1 and <= 1 ? native.SteerInputRaw : 0,
            FuelCapacity = Known(native.FuelCapacity), FuelLevel = native.FuelCapacity > 0 && native.FuelLeft >= 0
                ? Math.Clamp(native.FuelLeft / native.FuelCapacity, 0, 1) : 0,
            OilTemp = Known(native.EngineOilTemp), WaterTemp = Known(native.EngineTemp),
            OilPressure = Known(native.EngineOilPressure), FuelPressure = Known(native.FuelPressure),
            // Both APIs use rearward brake share. Keep the scale used elsewhere by the existing readers.
            BrakeBias = native.BrakeBias is >= 0 and <= 1 ? native.BrakeBias : 0,
            ABSActive = native.AidSettings.Abs == 5, AntiLockSetting = Math.Max(0, native.AbsSetting),
            TractionControlSetting = Math.Max(0, native.TractionControlSetting),
            TyreRPS = Wheels(native.TireRps), TyrePressure = Wheels(native.TirePressure),
            // Left, centre and right of each tread as the car sees it (the HUD's zones, Carlo's camber and pressure checks)
            TyreTempLeft = Tread(native.TireTemp, z => z.Left), TyreTempCenter = Tread(native.TireTemp, z => z.Center),
            TyreTempRight = Tread(native.TireTemp, z => z.Right), TyreTemp = Tread(native.TireTemp, z => z.Center),
            TyreWear = Wheels(native.TireWear).Select(w => w >= 0 ? 1 - Math.Clamp(w, 0, 1) : 0).ToArray(),
            // Grip per wheel (26 October 2026): load in newtons (-1 = not given) and the camber of the player's car in radians;
            // RaceRoom gives no slip angle
            TyreLoad = Wheels(native.TireLoad) is var load && load.Any(l => l > 0) ? load : null,
            TyreCamber = [Degrees(native.Player.Camber.FrontLeft), Degrees(native.Player.Camber.FrontRight),
                Degrees(native.Player.Camber.RearLeft), Degrees(native.Player.Camber.RearRight)],
            BrakeTemp = [Known(native.BrakeTemp.FrontLeft.CurrentTemp), Known(native.BrakeTemp.FrontRight.CurrentTemp),
                Known(native.BrakeTemp.RearLeft.CurrentTemp), Known(native.BrakeTemp.RearRight.CurrentTemp)],
            PitMode = native.InPitlane == 1 ? PitMode.InPit : PitMode.None,
            HighestFlag = Flag(native.Flags),
            // What the API gave that no coach used until 28 October 2026: the car's own temperature windows, race control,
            // the pit window, damage, the tyre, DRS and the force feedback
            TyreTempWindow = Window(native.TireTemp.FrontLeft.ColdTemp, native.TireTemp.FrontLeft.OptimalTemp, native.TireTemp.FrontLeft.HotTemp),
            BrakeTempWindow = Window(native.BrakeTemp.FrontLeft.ColdTemp, native.BrakeTemp.FrontLeft.OptimalTemp, native.BrakeTemp.FrontLeft.HotTemp),
            TrackLimitWarnings = native.CutTrackWarnings >= 0 ? native.CutTrackWarnings : -1,
            IncidentPoints = native.IncidentPoints >= 0 ? native.IncidentPoints : -1,
            MaxIncidentPoints = native.MaxIncidentPoints > 0 ? native.MaxIncidentPoints : -1,
            YellowPlacesGained = Math.Max(0, native.Flags.YellowPositionsGained),
            YellowCausedByPlayer = native.Flags.YellowCausedIt == 1,
            YellowAtLapDistance = float.IsFinite(native.Flags.ClosestYellowDistanceIntoTrack) && native.Flags.ClosestYellowDistanceIntoTrack >= 0
                ? native.Flags.ClosestYellowDistanceIntoTrack : -1f,
            // The penalty of the player's own car: the shared Penalties block is outdated for drive-through and stop-and-go
            PitSchedule = penalty switch { 0 => PitSchedule.DriveThrough, 1 => PitSchedule.StopGo, _ => PitSchedule.None },
            PenaltyReason = penalty >= 0 ? native.DriverData[me].PenaltyReason : -1,
            OpenPenalty = penalty switch { 3 => RacePenalty.Time, 4 => RacePenalty.SlowDown, _ => RacePenalty.None },
            PitWindow = native.PitWindowStatus switch
            {
                1 => PitWindowState.Closed, 2 => PitWindowState.Open, 3 => PitWindowState.Stopping, 4 => PitWindowState.Done,
                _ => PitWindowState.None,
            },
            PitWindowStart = native.PitWindowStatus > 0 && native.PitWindowStart > 0 ? native.PitWindowStart : -1,
            PitWindowEnd = native.PitWindowStatus > 0 && native.PitWindowEnd > 0 ? native.PitWindowEnd : -1,
            PitWindowInMinutes = timed,
            // Carlo's "mandatory stop next lap / this lap" (CarHealth) at the window's last lap, until the stop is made
            EnforcedPitStopLap = !timed && native.PitWindowStatus is 1 or 2 && native.PitWindowEnd > 0 ? native.PitWindowEnd : 0,
            // 1 is a whole part, 0 a broken one (the aero "a bit arbitrary" by the header); PitCrew counts damage up from 0
            AeroDamage = Damage(native.CarDamage.Aerodynamics), EngineDamage = Damage(native.CarDamage.Engine),
            GearboxDamage = Damage(native.CarDamage.Transmission), SuspensionDamageOverall = Damage(native.CarDamage.Suspension),
            TyreCompound = Compound(native.TireTypeFront, native.TireSubtypeFront) is { } front
                ? [front, front, Compound(native.TireTypeRear, native.TireSubtypeRear) ?? front, Compound(native.TireTypeRear, native.TireSubtypeRear) ?? front]
                : ["", "", "", ""],
            DrsState = (native.Drs.Equipped == 1 ? DrsState.Installed : DrsState.None)
                | (native.Drs.Available == 1 ? DrsState.AvailableNow : DrsState.None)
                | (native.Drs.Engaged == 1 ? DrsState.Active : DrsState.None),
            // Since 3.6 the number the in-game FFB graph plots (before: an older measure, not trusted for clipping)
            SteeringForceOutput = v36 && liveCar && double.IsFinite(native.Player.SteeringForcePercentage)
                ? (float)native.Player.SteeringForcePercentage : float.NaN,
            Start = v36 && native.SessionType == 2 ? StartOf(native, me, count) : null,
            // Weather is absent from this API. The zero-valued model defaults are not evidence of a dry track.
            Replay = new ReplayTelemetry
            {
                Active = replay,
                // The high-detail Player block is explicitly the player's vehicle, while the viewed camera is not given.
                // Its simulation clock is not a documented replay cursor. Use coherent field motion instead.
                FieldAvailable = participants.Length > 0, WeatherAvailable = false, RaceClockAvailable = false,
                VehicleTelemetryAvailable = !replay && native.ControlType == 0,
                InputsAvailable = !replay && native.ControlType == 0,
                WheelTelemetryAvailable = !replay && native.ControlType == 0,
            },
        };
        return data;
    }

    /// <summary>Cold, optimal and hot (°C) when they are in that order; the HUD's colours for a car the game knows.</summary>
    private static float[]? Window(float cold, float optimal, float hot) =>
        float.IsFinite(cold) && float.IsFinite(hot) && cold > 0 && optimal > cold && hot > optimal ? [cold, optimal, hot] : null;

    /// <summary>The API's 1 = whole, 0 = broken, -1 = not given, as PitCrew's damage 0..1.</summary>
    private static float Damage(float health) => float.IsFinite(health) && health is >= 0 and <= 1 ? 1 - health : 0;

    /// <summary>The tyre by the API's type and subtype, named so TyreCompounds can tell soft from hard.</summary>
    private static string? Compound(int type, int subtype) => subtype switch
    {
        2 => "Soft", 3 => "Medium", 4 => "Hard", 0 => "Primary", 1 => "Alternate",
        _ => type switch { 0 => "Option", 1 => "Prime", _ => null },
    };

    /// <summary>The player's race start (3.6); the car to follow by its driver's name.</summary>
    private static StartProcedure StartOf(N.Shared native, int me, int count)
    {
        string? follow = null;
        for (int i = 0; i < count && native.FormationFollowSlotId >= 0; i++)
            if (native.DriverData[i].DriverInfo.SlotId == native.FormationFollowSlotId) { follow = Text(native.DriverData[i].DriverInfo.Name); break; }
        float Metres(float v) => float.IsFinite(v) && v >= 0 ? v : -1f;
        return new StartProcedure
        {
            Mode = native.StartMode is >= 0 and <= 2 ? (StartMode)native.StartMode : StartMode.Unknown,
            Groups = native.StartGroupCount > 0 ? native.StartGroupCount : -1,
            Group = me >= 0 && native.DriverData[me].StartGroup >= 0 ? native.DriverData[me].StartGroup : -1,
            Phase = me >= 0 && native.DriverData[me].StartPhase is >= 0 and <= 2 ? (StartPhase)native.DriverData[me].StartPhase : StartPhase.Unknown,
            FormationSlot = me >= 0 && native.DriverData[me].FormationSlot >= 0 ? native.DriverData[me].FormationSlot : -1,
            FormationSpeed = Metres(native.FormationSpeedLimit), LeaderMinimumSpeed = Metres(native.FormationPaceFloor),
            CorridorLapDistance = Metres(native.StartCorridorLapDistance),
            KeepRight = native.FormationSide switch { 0 => false, 1 => true, _ => null },
            Follow = string.IsNullOrEmpty(follow) ? null : follow,
            PitLaneWait = Metres(native.PitlaneStartDelayRemaining),
            Offence = native.StartPenaltyPending is 1 or 2 ? (StartOffence)native.StartPenaltyPending : StartOffence.None,
        };
    }

    private static string Text(byte[]? bytes) => bytes == null ? "" : Encoding.UTF8.GetString(bytes.AsSpan(0,
        Array.IndexOf(bytes, (byte)0) is int end && end >= 0 ? end : bytes.Length)).Trim();
    private static float Known(float value) => float.IsFinite(value) && value >= 0 ? value : 0;
    private static float Finite(float value) => float.IsFinite(value) ? value : 0;
    private static float Time(float value) => float.IsFinite(value) && value >= 0 ? value : -1;
    private static float Input(float value) => float.IsFinite(value) && value is >= 0 and <= 1 ? value : 0;
    private static float[] Vector(N.Vector3<float> v) => [Finite(v.X), Finite(v.Y), Finite(v.Z)];
    private static float[] Vector(N.Vector3<double> v) => [(float)(double.IsFinite(v.X) ? v.X : 0),
        (float)(double.IsFinite(v.Y) ? v.Y : 0), (float)(double.IsFinite(v.Z) ? v.Z : 0)];
    private static float[] Tread(N.TireData<N.TireTempInformation> t, Func<N.TireTemperature<float>, float> zone) =>
        [Known(zone(t.FrontLeft.CurrentTemp)), Known(zone(t.FrontRight.CurrentTemp)),
         Known(zone(t.RearLeft.CurrentTemp)), Known(zone(t.RearRight.CurrentTemp))];
    private static float[] Wheels(N.TireData<float> v) => [Finite(v.FrontLeft), Finite(v.FrontRight), Finite(v.RearLeft), Finite(v.RearRight)];
    private static float Degrees(double radians) => double.IsFinite(radians) ? (float)(radians * 180.0 / Math.PI) : 0f;
    private static RaceState Race(int finish, int phase) => finish switch
    {
        1 => RaceState.Finished, 2 or 3 or 4 => RaceState.DNF, 5 => RaceState.Disqualified,
        _ => phase < 5 ? RaceState.NotStarted : RaceState.Racing,
    };
    private static FlagColour Flag(N.Flags flags) => flags.Black == 1 ? FlagColour.Black
        : flags.Yellow == 1 ? FlagColour.Yellow : flags.Blue == 1 ? FlagColour.Blue
        : flags.Green == 1 ? FlagColour.Green : FlagColour.None;
}
