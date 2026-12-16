// A frame as text: the race generator's Codec.cs (race/testdata/generator), extended for the engine. The fields the code
// under test reads, as changes against the frame before (tab-separated key=value; floats as their bits in hex, "~" for null).
// The keys are the Rust field names; race/codec.rs reads and writes the same text.
//
// Added for the engine (race/codec.rs reads them too):
//  - world_velocity (the spotter's direction of travel) and last_collision_magnitude (a hit on a rally stage), after
//    the race generator's fields;
//  - a participant's world position, a thirteenth part after the last lap, only when it is not 0,0,0.
//
// The Decoder turns the text back into a frame. The generator gives the engine the decoded frame, never the one it built:
// what the engine sees is exactly what the Rust test reads.
using System.Reflection;
using System.Text;
using PitCrewSharp.Core.Models;

sealed class Codec
{
    public static readonly (string Key, string Property)[] Fields =
    {
        ("track_name", "TrackName"), ("track_variation", "TrackVariation"), ("car_name", "CarName"),
        ("car_display_name", "CarDisplayName"), ("car_class", "CarClass"), ("player_name", "PlayerName"),
        ("online_lobby_id", "OnlineLobbyId"),
        ("track_length", "TrackLength"), ("lap_distance", "LapDistance"), ("current_lap_time", "CurrentLapTime"),
        ("last_lap_time", "LastLapTime"), ("best_lap_time", "BestLapTime"), ("sector1_time", "Sector1Time"),
        ("sector2_time", "Sector2Time"), ("sector3_time", "Sector3Time"),
        ("world_fastest_sector1", "WorldFastestSector1"), ("world_fastest_sector2", "WorldFastestSector2"),
        ("world_fastest_sector3", "WorldFastestSector3"), ("split_time_ahead", "SplitTimeAhead"),
        ("split_time_behind", "SplitTimeBehind"), ("session_time_remaining", "SessionTimeRemaining"),
        ("throttle", "Throttle"), ("brake", "Brake"), ("steering", "Steering"), ("clutch", "Clutch"),
        ("handbrake", "Handbrake"), ("speed", "Speed"), ("rpm", "RPM"), ("max_rpm", "MaxRPM"),
        ("boost_amount", "BoostAmount"), ("engine_torque", "EngineTorque"),
        ("turbo_boost_pressure", "TurboBoostPressure"), ("brake_bias", "BrakeBias"), ("fuel_level", "FuelLevel"),
        ("fuel_capacity", "FuelCapacity"), ("clutch_temp", "ClutchTemp"), ("clutch_wear", "ClutchWear"),
        ("steering_shaft_torque", "SteeringShaftTorque"), ("steering_force_raw", "SteeringForceRaw"), ("oil_temp", "OilTemp"), ("water_temp", "WaterTemp"),
        ("ambient_temp", "AmbientTemp"), ("track_temp", "TrackTemp"), ("aero_damage", "AeroDamage"),
        ("engine_damage", "EngineDamage"), ("battery_charge", "BatteryCharge"),
        ("brake_migration", "BrakeMigration"), ("rain_density", "RainDensity"), ("snow_density", "SnowDensity"),
        ("wind_speed", "WindSpeed"), ("session_duration", "SessionDuration"),
        ("position", "Position"), ("num_participants", "NumParticipants"), ("current_lap", "CurrentLap"),
        ("laps_completed", "LapsCompleted"), ("current_sector", "CurrentSector"), ("gear", "Gear"),
        ("num_gears", "NumGears"), ("anti_lock_setting", "AntiLockSetting"),
        ("traction_control_setting", "TractionControlSetting"), ("tyres_out", "TyresOut"),
        ("electric_motor_state", "ElectricMotorState"), ("motor_map", "MotorMap"), ("num_sectors", "NumSectors"),
        ("version", "Version"), ("sequence_number", "SequenceNumber"), ("car_flags", "CarFlags"),
        ("crash_state", "CrashState"), ("drs_state", "DrsState"), ("laps_in_event", "LapsInEvent"),
        ("viewing_other_car", "ViewingOtherCar"), ("lap_invalidated", "LapInvalidated"), ("abs_active", "ABSActive"),
        ("lap_validity_known", "LapValidityKnown"), ("previous_lap_valid", "PreviousLapValid"),
        ("game_state", "GameState"), ("session_state", "SessionState"), ("race_state", "RaceState"),
        ("pit_mode", "PitMode"), ("pit_schedule", "PitSchedule"), ("highest_flag", "HighestFlag"),
        ("flag_reason", "FlagReason"), ("yellow_flag_state", "YellowFlagState"),
        ("ers_deployment_mode", "ErsDeploymentMode"),
        ("tyre_temp", "TyreTemp"), ("tyre_temp_left", "TyreTempLeft"), ("tyre_temp_center", "TyreTempCenter"),
        ("tyre_temp_right", "TyreTempRight"), ("tyre_wear", "TyreWear"), ("tyre_pressure", "TyrePressure"),
        ("brake_temp", "BrakeTemp"), ("brake_damage", "BrakeDamage"), ("suspension_damage", "SuspensionDamage"),
        ("suspension_travel", "SuspensionTravel"), ("ride_height", "RideHeight"), ("tyre_rps", "TyreRPS"),
        ("tyre_height_above_ground", "TyreHeightAboveGround"), ("tyre_tread_temp", "TyreTreadTemp"),
        ("tyre_layer_temp", "TyreLayerTemp"), ("tyre_carcass_temp", "TyreCarcassTemp"),
        ("tyre_rim_temp", "TyreRimTemp"), ("tyre_internal_air_temp", "TyreInternalAirTemp"),
        ("wheel_local_position_y", "WheelLocalPositionY"),
        ("orientation", "Orientation"), ("local_velocity", "LocalVelocity"),
        ("angular_velocity", "AngularVelocity"), ("local_acceleration", "LocalAcceleration"),
        ("world_position", "WorldPosition"), ("wings", "Wings"), ("terrain", "Terrain"),
        ("tyre_compound", "TyreCompound"),
        ("tyre_slip_angle", "TyreSlipAngle"), ("tyre_load", "TyreLoad"), ("tyre_camber", "TyreCamber"),
        ("tyre_aligning_torque", "TyreAligningTorque"),
        // engine:
        ("world_velocity", "WorldVelocity"), ("last_collision_magnitude", "LastCollisionMagnitude"),
    };

    public static readonly PropertyInfo[] Properties =
        Fields.Select(f => typeof(TelemetryData).GetProperty(f.Property) ?? throw new InvalidOperationException(f.Property)).ToArray();

    public static string H(float f) => BitConverter.SingleToInt32Bits(f).ToString("x8");
    public static string HD(double d) => BitConverter.DoubleToInt64Bits(d).ToString("x16");
    public static float F(string h) => BitConverter.Int32BitsToSingle(Convert.ToInt32(h, 16));

    private static string Text(object? v) => v switch
    {
        null => "~",
        string s => s.Contains('\t') || s.Contains('\n') ? throw new InvalidOperationException("a tab in a text") : s,
        float f => H(f),
        bool b => b ? "1" : "0",
        float[] a => string.Join(',', a.Select(H)),
        uint[] a => string.Join(',', a),
        string[] a => string.Join('|', a),
        Enum e => Convert.ToInt64(e).ToString(),
        _ => Convert.ToInt64(v).ToString(),
    };

    private static string Participant(ParticipantData p)
    {
        var text = string.Join('|',
            p.VehicleId ?? "", p.IsActive ? "1" : "0", p.Name ?? "", p.CarClass ?? "", p.RacePosition, p.LapsCompleted,
            H(p.CurrentLapDistance), H(p.Speed), (int)p.RaceState, (int)p.PitMode, H(p.FastestLapTime), H(p.LastLapTime));
        if (p.WorldPosition is { Length: >= 3 } w && (w[0] != 0 || w[1] != 0 || w[2] != 0))
            text += "|" + string.Join(',', w.Take(3).Select(H));
        return text;
    }

    private readonly Dictionary<string, string> _last = new();

    public Codec()
    {
        Emit(new TelemetryData());
    }

    /// <summary>The frame as its changes against the one before ("" when nothing changed).</summary>
    public string Emit(TelemetryData t)
    {
        if (t.Replay != null || t.TrackLimits != null || t.OtherCars.Length > 0)
            throw new InvalidOperationException("the engine generator writes no replay, track limits or position-only cars");
        var now = new List<(string Key, string Value)>();
        for (int i = 0; i < Fields.Length; i++) now.Add((Fields[i].Key, Text(Properties[i].GetValue(t))));
        now.Add(("participants", t.Participants.Length.ToString()));
        for (int i = 0; i < t.Participants.Length; i++) now.Add(("p" + i, Participant(t.Participants[i])));
        var sb = new StringBuilder();
        foreach (var (key, value) in now)
        {
            if (_last.TryGetValue(key, out var old) && old == value) continue;
            _last[key] = value;
            if (sb.Length > 0) sb.Append('\t');
            sb.Append(key).Append('=').Append(value);
        }
        // a participant that is gone must come back as new
        foreach (var key in _last.Keys.Where(k => k.Length > 1 && k[0] == 'p' && char.IsDigit(k[1]) && int.Parse(k[1..]) >= t.Participants.Length).ToList())
            _last.Remove(key);
        return sb.ToString();
    }
}

/// <summary>Reads the text back: every frame a new TelemetryData from all the values so far.</summary>
sealed class Decoder
{
    private readonly Dictionary<string, string> _values = new();
    private int _participants;
    private static readonly Dictionary<string, PropertyInfo> ByKey =
        Codec.Fields.Select((f, i) => (f.Key, Codec.Properties[i])).ToDictionary(x => x.Key, x => x.Item2);

    public TelemetryData Apply(string line)
    {
        foreach (var part in line.Split('\t'))
        {
            if (part.Length == 0) continue;
            int eq = part.IndexOf('=');
            string key = part[..eq], value = part[(eq + 1)..];
            if (key == "participants") _participants = int.Parse(value);
            _values[key] = value;
        }
        var t = new TelemetryData();
        foreach (var (key, value) in _values)
        {
            if (ByKey.TryGetValue(key, out var prop)) prop.SetValue(t, Parse(prop.PropertyType, value));
        }
        var field = new ParticipantData[_participants];
        for (int i = 0; i < _participants; i++)
        {
            var p = _values["p" + i].Split('|');
            field[i] = new ParticipantData
            {
                VehicleId = p[0], IsActive = p[1] == "1", Name = p[2], CarClass = p[3], RacePosition = int.Parse(p[4]),
                LapsCompleted = int.Parse(p[5]), CurrentLapDistance = Codec.F(p[6]), Speed = Codec.F(p[7]),
                RaceState = (RaceState)int.Parse(p[8]), PitMode = (PitMode)int.Parse(p[9]),
                FastestLapTime = Codec.F(p[10]), LastLapTime = Codec.F(p[11]),
            };
            if (p.Length > 12) field[i].WorldPosition = p[12].Split(',').Select(Codec.F).ToArray();
        }
        t.Participants = field;
        return t;
    }

    private static object? Parse(Type type, string v)
    {
        if (v == "~" && (type == typeof(string) || type == typeof(bool?) || type == typeof(float[]))) return null;
        if (type == typeof(string)) return v;
        if (type == typeof(float)) return Codec.F(v);
        if (type == typeof(bool)) return v == "1";
        if (type == typeof(bool?)) return v == "1";
        if (type == typeof(float[])) return v.Length == 0 ? Array.Empty<float>() : v.Split(',').Select(Codec.F).ToArray();
        if (type == typeof(uint[])) return v.Length == 0 ? Array.Empty<uint>() : v.Split(',').Select(uint.Parse).ToArray();
        if (type == typeof(string[])) return v.Split('|');
        if (type.IsEnum) return Enum.ToObject(type, long.Parse(v));
        if (type == typeof(int)) return int.Parse(v);
        if (type == typeof(uint)) return uint.Parse(v);
        throw new InvalidOperationException("a field of type " + type);
    }
}
