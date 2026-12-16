// A frame as text, for the golden files: the fields the code under test reads, as changes against the frame before
// (tab-separated key=value; floats as their bits in hex, "~" for null). The keys are the Rust field names; the Rust
// tests (race/codec.rs) read and write the same text.
using System.Reflection;
using System.Text;
using PitCrewSharp.Core.Models;

sealed class Codec
{
    private static readonly (string Key, string Property)[] Fields =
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
    };

    private static readonly PropertyInfo[] Properties =
        Fields.Select(f => typeof(TelemetryData).GetProperty(f.Property) ?? throw new InvalidOperationException(f.Property)).ToArray();

    public static string H(float f) => BitConverter.SingleToInt32Bits(f).ToString("x8");
    public static string HD(double d) => BitConverter.DoubleToInt64Bits(d).ToString("x16");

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

    private static string Replay(ReplayTelemetry? r) => r == null ? "~" : string.Join(';',
        r.Active is bool a ? (a ? "1" : "0") : "~", r.PositionSeconds is double p ? HD(p) : "~",
        r.PlaybackSpeed is float s ? H(s) : "~", r.FocusId, r.TimelineId,
        r.FocusWorldPosition is { Length: >= 3 } w ? string.Join(',', w.Take(3).Select(H)) : "~",
        r.FocusDistanceMeters is double d ? HD(d) : "~",
        r.VehicleTelemetryAvailable ? "1" : "0", r.InputsAvailable ? "1" : "0", r.WheelTelemetryAvailable ? "1" : "0",
        r.FieldAvailable ? "1" : "0", r.WeatherAvailable ? "1" : "0", r.RaceClockAvailable ? "1" : "0");

    private static string Participant(ParticipantData p) => string.Join('|',
        p.VehicleId ?? "", p.IsActive ? "1" : "0", p.Name ?? "", p.CarClass ?? "", p.RacePosition, p.LapsCompleted,
        H(p.CurrentLapDistance), H(p.Speed), (int)p.RaceState, (int)p.PitMode, H(p.FastestLapTime), H(p.LastLapTime));

    private readonly Dictionary<string, string> _last = new();

    public Codec()
    {
        Emit(new TelemetryData());
    }

    /// <summary>The frame as its changes against the one before ("" when nothing changed).</summary>
    public string Emit(TelemetryData t)
    {
        var now = new List<(string Key, string Value)>();
        for (int i = 0; i < Fields.Length; i++) now.Add((Fields[i].Key, Text(Properties[i].GetValue(t))));
        now.Add(("replay", Replay(t.Replay)));
        now.Add(("track_limits", TrackLimitTelemetryCodec.Serialize(t.TrackLimits) ?? "~"));
        now.Add(("other_cars", string.Join(';', t.OtherCars.Select(c => $"{c.Id},{H(c.X)},{H(c.Y)},{H(c.Z)}"))));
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
