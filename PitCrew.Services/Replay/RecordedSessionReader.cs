using System.Globalization;
using System.Data.Common;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services.Replay;

/// <summary>
/// Recorded sessions from a telemetry.db played back as if a game sent them, for PitCrew.exe --replay (MainWindow.Replay.cs)
/// and tools/session-replay: one stored frame per <see cref="ReadTelemetry"/> (the app reads at 20 Hz, the rate it recorded
/// at), the menu for a few seconds after each session, and the menu for good after the last. The app then does what it did
/// live: starts a session, finishes laps, saves telemetry, and the coaches talk.
///
/// A recording doesn't hold everything a game sends, so the rest is filled in the way the game would: in-game and racing,
/// the session's track, car, type and setup, a sequence number per frame, the last lap time once the lap count goes up
/// (from lap_times, else the lap's own clock on its last frame) and the best valid lap so far. Not there: the other cars
/// (no participants), and the time in the pits or the garage (only live driving was stored), which is a jump here.
/// </summary>
public sealed class RecordedSessionReader : ITelemetryReader
{
    /// <summary>Menu frames after a session: three seconds, long enough for the app to close it.</summary>
    public const int MenuFrames = 60;

    private readonly List<Recording> _sessions = new();
    private int _session;
    private int _frame;
    private int _menu;
    private uint _sequence;
    private bool _connected;

    public string GameName => _sessions.Count > 0 ? _sessions[Math.Min(_session, _sessions.Count - 1)].GameName : "";
    public bool IsConnected => _connected;
    public event EventHandler<bool>? ConnectionChanged;

    /// <summary>Every session played and the menu shown after the last.</summary>
    public bool Finished { get; private set; }

    /// <summary>Frames given so far, menu frames included: the replay's own clock (50 ms each).</summary>
    public long FramesRead { get; private set; }

    /// <summary>When the frame just given was recorded (UTC); a menu frame 50 ms after the one before. For a run that keeps the
    /// drive's own time instead of the wall's (tools/recorder-sim): the app read at about 18 frames a second, not 20.</summary>
    public DateTime RecordedAt { get; private set; }

    public IReadOnlyList<int> SessionIds => _sessions.Select(s => s.Id).ToList();
    public int TotalFrames => _sessions.Sum(s => s.Frames.Count);

    public RecordedSessionReader(string databasePath, IEnumerable<int> sessionIds)
    {
        using var conn = LocalTelemetryDatabase.CreateConnection(databasePath, readOnly: true);
        conn.Open();
        foreach (var id in sessionIds)
        {
            var recording = Load(conn, id);
            if (recording != null) _sessions.Add(recording);
        }
    }

    public bool TryConnect()
    {
        if (_connected) return true;
        _connected = true;
        ConnectionChanged?.Invoke(this, true);
        return true;
    }

    public void Disconnect()
    {
        if (!_connected) return;
        _connected = false;
        ConnectionChanged?.Invoke(this, false);
    }

    public TelemetryData? ReadTelemetry()
    {
        if (!_connected) TryConnect();
        if (_sessions.Count == 0)
        {
            Finished = true;
            return null;
        }

        TelemetryData t;
        var recording = _sessions[_session];
        if (_frame < recording.Frames.Count)
        {
            RecordedAt = recording.Times[_frame];
            t = recording.Frames[_frame++];
        }
        else
        {
            RecordedAt = RecordedAt.AddMilliseconds(50);
            t = Menu(recording);
            if (++_menu >= MenuFrames)
            {
                if (_session + 1 < _sessions.Count)
                {
                    _session++;
                    _frame = 0;
                    _menu = 0;
                }
                else
                {
                    Finished = true;
                }
            }
        }
        t.SequenceNumber = ++_sequence;
        t.Timestamp = DateTime.UtcNow;
        FramesRead++;
        return t;
    }

    public void Dispose() => _sessions.Clear();

    /// <summary>The game's menu after a session: the car standing still, nothing driving.</summary>
    private static TelemetryData Menu(Recording recording)
    {
        var last = recording.Frames.Count > 0 ? recording.Frames[^1] : null;
        return new TelemetryData
        {
            GameState = GameState.FrontEnd,
            SessionState = recording.Type,
            TrackName = recording.Track,
            TrackVariation = recording.Variation,
            CarName = recording.Car,
            CarClass = recording.CarClass,
            TrackLength = recording.TrackLength,
            LapsCompleted = last?.LapsCompleted ?? 0,
            LastLapTime = last?.LastLapTime ?? 0,
            BestLapTime = last?.BestLapTime ?? 0,
        };
    }

    private sealed class Recording
    {
        public int Id;
        public string GameName = "";
        public string Track = "", Variation = "", Car = "", CarClass = "";
        public float TrackLength;
        public SessionState Type;
        public readonly List<TelemetryData> Frames = new();
        public readonly List<DateTime> Times = new();
    }

    private static Recording? Load(DbConnection conn, int id)
    {
        Recording? r = null;
        int antiLock = 0, traction = 0, numGears = 0;
        float fuelCapacity = 0, maxRpm = 0;
        var compounds = new string[4] { "", "", "", "" };
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT track, track_variation, car, car_class, session_type, track_length, game_name,
                setup_anti_lock, setup_traction_control, setup_fuel_capacity, setup_max_rpm, setup_num_gears,
                setup_tyre_compound_fl, setup_tyre_compound_fr, setup_tyre_compound_rl, setup_tyre_compound_rr
                FROM sessions WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var row = cmd.ExecuteReader();
            if (!row.Read()) return null;
            r = new Recording
            {
                Id = id,
                Track = Text(row, 0),
                Variation = Text(row, 1),
                Car = Text(row, 2),
                CarClass = Text(row, 3),
                Type = Enum.TryParse<SessionState>(Text(row, 4), out var type) ? type : SessionState.Practice,
                TrackLength = Real(row, 5),
                GameName = Text(row, 6),
            };
            antiLock = (int)Real(row, 7);
            traction = (int)Real(row, 8);
            fuelCapacity = Real(row, 9);
            maxRpm = Real(row, 10);
            numGears = (int)Real(row, 11);
            for (int i = 0; i < 4; i++) compounds[i] = Text(row, 12 + i);
        }

        // The laps as the app saved them: lap_number is the stored lap count of the lap + 1.
        var laps = new Dictionary<int, (float Time, bool Valid)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT lap_number, lap_time, valid FROM lap_times WHERE session_id = $id ORDER BY id";
            cmd.Parameters.AddWithValue("$id", id);
            using var row = cmd.ExecuteReader();
            while (row.Read()) laps[row.GetInt32(0)] = (row.GetFloat(1), row.IsDBNull(2) || row.GetInt32(2) != 0);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT * FROM telemetry WHERE session_id = $id ORDER BY id";
            cmd.Parameters.AddWithValue("$id", id);
            using var row = cmd.ExecuteReader();
            var col = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < row.FieldCount; i++) col[row.GetName(i)] = i;
            float F(string name, float missing = 0f) => col.TryGetValue(name, out var i) && !row.IsDBNull(i) ? (float)row.GetDouble(i) : missing;
            int I(string name, int missing = 0) => col.TryGetValue(name, out var i) && !row.IsDBNull(i) ? (int)row.GetInt64(i) : missing;
            string? S(string name) => col.TryGetValue(name, out var i) && !row.IsDBNull(i) ? row.GetString(i) : null;
            float[] F4(string name) => new[] { F(name + "_fl"), F(name + "_fr"), F(name + "_rl"), F(name + "_rr") };
            float[] F3(string name) => new[] { F(name + "_x"), F(name + "_y"), F(name + "_z") };

            int lastLap = int.MinValue;
            float lastLapTime = 0, bestLap = 0, clockAtLastFrame = 0;
            while (row.Read())
            {
                int lap = I("lap");
                if (lastLap != int.MinValue && lap > lastLap)
                {
                    // The lap that just ended had count lastLap, so lap_times numbers it lastLap + 1.
                    if (laps.TryGetValue(lastLap + 1, out var saved))
                    {
                        lastLapTime = saved.Time;
                        if (saved.Valid && (bestLap <= 0 || saved.Time < bestLap)) bestLap = saved.Time;
                    }
                    else
                    {
                        lastLapTime = clockAtLastFrame;
                    }
                }
                lastLap = lap;

                var t = new TelemetryData
                {
                    TyresOut = I("tyres_out", -1) is >= 0 and <= 4 ? I("tyres_out") : -1,
                    TrackLimits = TrackLimitTelemetryCodec.Deserialize(S("track_limits_json")),
                    GameState = GameState.IngamePlaying,
                    SessionState = r.Type,
                    RaceState = RaceState.Racing,
                    TrackName = r.Track,
                    TrackVariation = r.Variation,
                    CarName = r.Car,
                    CarDisplayName = r.GameName == "Assetto Corsa" ? AcContentNames.Car(r.Car) ?? "" : "",
                    CarClass = r.CarClass,
                    TrackLength = r.TrackLength,
                    AntiLockSetting = antiLock,
                    TractionControlSetting = traction,
                    FuelCapacity = fuelCapacity,
                    MaxRPM = maxRpm,
                    NumGears = numGears,
                    TyreCompound = (string[])compounds.Clone(),

                    LapsCompleted = lap,
                    CurrentLap = lap + 1,
                    LapDistance = F("lap_distance"),
                    CurrentSector = I("current_sector"),
                    LapInvalidated = I("lap_invalidated") != 0,
                    Position = I("position"),
                    CurrentLapTime = F("lap_time"),
                    LastLapTime = lastLapTime,
                    BestLapTime = bestLap,
                    Sector1Time = F("sector1_time"),
                    Sector2Time = F("sector2_time"),
                    Sector3Time = F("sector3_time"),
                    SplitTimeAhead = F("split_ahead"),
                    SplitTimeBehind = F("split_behind"),

                    Throttle = F("throttle"),
                    Brake = F("brake"),
                    Steering = F("steering"),
                    Clutch = F("clutch"),
                    Handbrake = F("handbrake"),

                    Speed = F("speed"),
                    RPM = F("rpm"),
                    Gear = I("gear"),
                    BoostAmount = F("boost_amount"),
                    EngineTorque = F("engine_torque"),
                    TurboBoostPressure = F("turbo_boost"),
                    BrakeBias = F("brake_bias"),
                    FuelLevel = F("fuel_level"),

                    LocalAcceleration = F3("local_accel"),
                    Orientation = F3("orientation"),
                    WorldPosition = F3("world_pos"),
                    AngularVelocity = F3("angular_vel"),
                    LocalVelocity = F3("local_vel"),

                    TyreTemp = F4("tyre_temp"),
                    TyreTempLeft = F4("tyre_temp_left"),
                    TyreTempCenter = F4("tyre_temp_center"),
                    TyreTempRight = F4("tyre_temp_right"),
                    TyreWear = F4("tyre_wear"),
                    TyrePressure = F4("tyre_pressure"),
                    BrakeTemp = F4("brake_temp"),
                    BrakeDamage = F4("brake_damage"),
                    SuspensionDamage = F4("suspension_damage"),
                    SuspensionTravel = F4("suspension_travel"),
                    RideHeight = F4("ride_height"),
                    TyreRPS = F4("tyre_rps"),
                    Terrain = new[] { (uint)I("terrain_fl"), (uint)I("terrain_fr"), (uint)I("terrain_rl"), (uint)I("terrain_rr") },
                    TyreTreadTemp = F4("tyre_tread_temp"),
                    TyreLayerTemp = F4("tyre_layer_temp"),
                    TyreCarcassTemp = F4("tyre_carcass_temp"),
                    TyreRimTemp = F4("tyre_rim_temp"),
                    TyreInternalAirTemp = F4("tyre_air_temp"),
                    TyreHeightAboveGround = F4("tyre_height"),
                    WheelLocalPositionY = F4("wheel_pos_y"),

                    OilTemp = F("oil_temp"),
                    WaterTemp = F("water_temp"),
                    AmbientTemp = F("ambient_temp"),
                    TrackTemp = F("track_temp"),
                    AeroDamage = F("aero_damage"),
                    EngineDamage = F("engine_damage"),
                    CrashState = (uint)I("crash_state"),
                    ClutchTemp = F("clutch_temp"),
                    ClutchWear = F("clutch_wear"),

                    PitMode = (PitMode)I("pit_mode"),
                    PitSchedule = (PitSchedule)I("pit_schedule"),
                    HighestFlag = (FlagColour)I("flag_colour"),
                    FlagReason = (FlagReason)I("flag_reason"),
                    YellowFlagState = (YellowFlagState)I("yellow_flag_state"),
                    DrsState = (DrsState)I("drs_state"),
                    ErsDeploymentMode = (ErsDeploymentMode)I("ers_mode"),
                    BatteryCharge = F("battery_charge", -1f),
                    ElectricMotorState = I("electric_motor_state"),
                    BrakeMigration = F("brake_migration", -1f),
                    MotorMap = I("motor_map", -1),

                    RainDensity = F("rain_density"),
                    SnowDensity = F("snow_density"),
                    WindSpeed = F("wind_speed"),
                    Wings = new[] { F("wing_front"), F("wing_rear") },

                    WorldFastestSector1 = F("world_fastest_s1"),
                    WorldFastestSector2 = F("world_fastest_s2"),
                    WorldFastestSector3 = F("world_fastest_s3"),
                    NumSectors = I("num_sectors"),
                };
                t.LapValidityKnown = t.TrackLimits?.JoinedLapValidityKnown
                    ?? (r.GameName.Equals("Assetto Corsa", StringComparison.OrdinalIgnoreCase) ? false : (bool?)null);
                t.PreviousLapValid = t.TrackLimits?.JoinedPreviousLapValid;
                clockAtLastFrame = t.CurrentLapTime;
                r.Frames.Add(t);
                r.Times.Add(col.TryGetValue("timestamp", out var ts) && !row.IsDBNull(ts)
                    && DateTime.TryParse(row.GetString(ts), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
                    ? at : (r.Times.Count > 0 ? r.Times[^1].AddMilliseconds(50) : DateTime.UnixEpoch));
            }
        }
        return r;
    }

    private static string Text(DbDataReader row, int i) => row.IsDBNull(i) ? "" : Convert.ToString(row.GetValue(i), CultureInfo.InvariantCulture) ?? "";

    private static float Real(DbDataReader row, int i) =>
        row.IsDBNull(i) ? 0f : (float)Convert.ToDouble(row.GetValue(i), CultureInfo.InvariantCulture);
}
