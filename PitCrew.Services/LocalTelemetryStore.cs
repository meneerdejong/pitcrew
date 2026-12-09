using System.Data.SQLite;
using System.Text.Json;

namespace PitCrewSharp.Services;

/// <summary>
/// Local SQLite storage for telemetry data
/// Data is stored locally first, then synced to server on user request
/// Stores complete AMS2 shared memory data for coaching analysis
/// </summary>
public partial class LocalTelemetryStore : IDisposable
{
    private SQLiteConnection? _connection;
    private string _dbPath = "";
    private int _currentSessionId;
    
    public bool IsInitialized => _connection != null;
    public int CurrentSessionId => _currentSessionId;
    public int TotalRecords { get; private set; }
    public string? LastInitError { get; private set; }

    public bool Initialize(string? basePath = null)
    {
        try
        {
            // Close existing connection if re-initializing
            if (_connection != null)
            {
                TryFlushHeldTelemetry();
                _heldTelemetry.Clear();          // rows of the old database never go into the new one
                _writerBusyUntil = DateTime.MinValue;
                CloseWriter();
                _currentSessionId = 0;
                System.Diagnostics.Debug.WriteLine("[LocalStore] Closed previous connection for re-init");
            }

            string dataFolder;
            if (!string.IsNullOrEmpty(basePath))
            {
                // Per-user data folder provided
                dataFolder = basePath;
            }
            else
            {
                // Default: %LocalAppData%\PitCrew\Data
                var appDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PitCrew");
                dataFolder = Path.Combine(appDataFolder, "Data");
            }

            Directory.CreateDirectory(dataFolder);
            _dbPath = Path.Combine(dataFolder, "telemetry.db");

            var builder = new SQLiteConnectionStringBuilder { Version = 3 };
            // The native provider's filename parser does not preserve mixed quotes on Unix.
            // A percent-encoded SQLite URI keeps all valid Linux filename characters literal.
            if (OperatingSystem.IsLinux()) builder.FullUri = new Uri(Path.GetFullPath(_dbPath)).AbsoluteUri;
            else builder.DataSource = _dbPath;
            var connectionString = builder.ConnectionString;
            _connection = new SQLiteConnection(connectionString);
            _connection.Open();
            UseWriteAheadLog(_connection);

            CreateTables();
            MigrateIfNeeded();
            CloseUnendedRecordings();
            UpdateRecordCount();

            System.Diagnostics.Debug.WriteLine($"[LocalStore] Initialized: {_dbPath}");
            return true;
        }
        catch (Exception ex)
        {
            LastInitError = $"{ex.GetType().Name}: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"LocalStore init failed: {ex}");
            return false;
        }
    }

    /// <summary>
    /// A recording of this app that never ended (the app closed or crashed during the race, or another game was started: ACC
    /// to RaceRoom, 26 October 2026) ends at its last frame. Without ended_at its upload is never completed and the server keeps
    /// its laps out of every ranking for good. Nothing records while the database opens; older and downloaded sessions are
    /// left as they are.
    /// </summary>
    private void CloseUnendedRecordings()
    {
        using var cmd = new SQLiteCommand(@"UPDATE sessions SET ended_at = COALESCE(
                (SELECT MAX(t.timestamp) FROM telemetry t WHERE t.session_id = sessions.id), started_at)
            WHERE ended_at IS NULL AND sync_origin = 'local'", _connection);
        int closed = cmd.ExecuteNonQuery();
        if (closed > 0) System.Diagnostics.Debug.WriteLine($"[LocalStore] {closed} unended recording(s) closed at their last frame");
    }

    private void CreateTables()
    {
        var sql = @"
            CREATE TABLE IF NOT EXISTS sessions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                server_id INTEGER,
                client_session_id TEXT,
                sync_origin TEXT NOT NULL DEFAULT 'legacy',
                upload_completion_pending INTEGER NOT NULL DEFAULT 0,
                pull_after_id INTEGER,
                pull_completed INTEGER NOT NULL DEFAULT 1,
                pull_offset INTEGER NOT NULL DEFAULT 0,
                telemetry_trimmed_at TEXT,
                track TEXT NOT NULL,
                track_variation TEXT,
                car TEXT NOT NULL,
                car_class TEXT,
                session_type TEXT NOT NULL,
                track_length REAL,
                started_at TEXT NOT NULL,
                ended_at TEXT,
                synced INTEGER DEFAULT 0,

                -- Session metadata (game, weather, setup)
                game_name TEXT,
                setup_brake_bias REAL,
                setup_tyre_pressure_fl REAL,
                setup_tyre_pressure_fr REAL,
                setup_tyre_pressure_rl REAL,
                setup_tyre_pressure_rr REAL,
                setup_anti_lock INTEGER,
                setup_traction_control INTEGER,
                setup_wing_front REAL,
                setup_wing_rear REAL,
                setup_fuel_capacity REAL,
                setup_fuel_start REAL,
                setup_tyre_compound_fl TEXT,
                setup_tyre_compound_fr TEXT,
                setup_tyre_compound_rl TEXT,
                setup_tyre_compound_rr TEXT,
                setup_ride_height_fl REAL,
                setup_ride_height_fr REAL,
                setup_ride_height_rl REAL,
                setup_ride_height_rr REAL,
                setup_ers_mode INTEGER,
                setup_max_rpm REAL,
                setup_num_gears INTEGER,
                weather_ambient_temp REAL,
                weather_track_temp REAL,
                weather_rain_density REAL,
                weather_wind_speed REAL,
                weather_avg_rain REAL,
                weather_max_rain REAL,
                weather_avg_ambient_temp REAL,
                weather_min_ambient_temp REAL,
                weather_max_ambient_temp REAL,
                weather_avg_track_temp REAL,
                weather_avg_wind_speed REAL
            );
            
            CREATE TABLE IF NOT EXISTS telemetry (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER NOT NULL,
                timestamp TEXT NOT NULL,
                
                -- Position & Lap
                lap INTEGER,
                lap_distance REAL,
                current_sector INTEGER,
                lap_invalidated INTEGER DEFAULT 0,
                tyres_out INTEGER,
                track_limits_json TEXT,
                position INTEGER,
                
                -- Timing
                lap_time REAL,
                sector1_time REAL,
                sector2_time REAL,
                sector3_time REAL,
                split_ahead REAL,
                split_behind REAL,
                
                -- Inputs (unfiltered)
                throttle REAL,
                brake REAL,
                steering REAL,
                clutch REAL,
                handbrake REAL,
                
                -- Car State
                speed REAL,
                rpm REAL,
                gear INTEGER,
                boost_amount REAL,
                engine_torque REAL,
                turbo_boost REAL,
                brake_bias REAL,
                
                -- Fuel
                fuel_level REAL,
                
                -- G-forces / Motion
                local_accel_x REAL,
                local_accel_y REAL,
                local_accel_z REAL,
                orientation_x REAL,
                orientation_y REAL,
                orientation_z REAL,
                world_pos_x REAL,
                world_pos_y REAL,
                world_pos_z REAL,
                angular_vel_x REAL,
                angular_vel_y REAL,
                angular_vel_z REAL,
                local_vel_x REAL,
                local_vel_y REAL,
                local_vel_z REAL,
                
                -- Tyres (FL/FR/RL/RR)
                tyre_temp_fl REAL, tyre_temp_fr REAL, tyre_temp_rl REAL, tyre_temp_rr REAL,
                tyre_temp_left_fl REAL, tyre_temp_left_fr REAL, tyre_temp_left_rl REAL, tyre_temp_left_rr REAL,
                tyre_temp_center_fl REAL, tyre_temp_center_fr REAL, tyre_temp_center_rl REAL, tyre_temp_center_rr REAL,
                tyre_temp_right_fl REAL, tyre_temp_right_fr REAL, tyre_temp_right_rl REAL, tyre_temp_right_rr REAL,
                tyre_wear_fl REAL, tyre_wear_fr REAL, tyre_wear_rl REAL, tyre_wear_rr REAL,
                tyre_pressure_fl REAL, tyre_pressure_fr REAL, tyre_pressure_rl REAL, tyre_pressure_rr REAL,
                brake_temp_fl REAL, brake_temp_fr REAL, brake_temp_rl REAL, brake_temp_rr REAL,
                brake_damage_fl REAL, brake_damage_fr REAL, brake_damage_rl REAL, brake_damage_rr REAL,
                suspension_damage_fl REAL, suspension_damage_fr REAL, suspension_damage_rl REAL, suspension_damage_rr REAL,
                suspension_travel_fl REAL, suspension_travel_fr REAL, suspension_travel_rl REAL, suspension_travel_rr REAL,
                ride_height_fl REAL, ride_height_fr REAL, ride_height_rl REAL, ride_height_rr REAL,
                tyre_rps_fl REAL, tyre_rps_fr REAL, tyre_rps_rl REAL, tyre_rps_rr REAL,
                terrain_fl INTEGER, terrain_fr INTEGER, terrain_rl INTEGER, terrain_rr INTEGER,
                tyre_tread_temp_fl REAL, tyre_tread_temp_fr REAL, tyre_tread_temp_rl REAL, tyre_tread_temp_rr REAL,
                tyre_layer_temp_fl REAL, tyre_layer_temp_fr REAL, tyre_layer_temp_rl REAL, tyre_layer_temp_rr REAL,
                tyre_carcass_temp_fl REAL, tyre_carcass_temp_fr REAL, tyre_carcass_temp_rl REAL, tyre_carcass_temp_rr REAL,
                tyre_rim_temp_fl REAL, tyre_rim_temp_fr REAL, tyre_rim_temp_rl REAL, tyre_rim_temp_rr REAL,
                tyre_air_temp_fl REAL, tyre_air_temp_fr REAL, tyre_air_temp_rl REAL, tyre_air_temp_rr REAL,
                tyre_height_fl REAL, tyre_height_fr REAL, tyre_height_rl REAL, tyre_height_rr REAL,
                wheel_pos_y_fl REAL, wheel_pos_y_fr REAL, wheel_pos_y_rl REAL, wheel_pos_y_rr REAL,
                -- Grip per wheel, NULL when the game gives none (slip angle as the game gives it, load N, camber degrees)
                tyre_slip_angle_fl REAL, tyre_slip_angle_fr REAL, tyre_slip_angle_rl REAL, tyre_slip_angle_rr REAL,
                tyre_load_fl REAL, tyre_load_fr REAL, tyre_load_rl REAL, tyre_load_rr REAL,
                tyre_camber_fl REAL, tyre_camber_fr REAL, tyre_camber_rl REAL, tyre_camber_rr REAL,
                -- What force feedback is made of: aligning torque per wheel (Nm, AC family), steering shaft torque (Nm, LMU)
                tyre_mz_fl REAL, tyre_mz_fr REAL, tyre_mz_rl REAL, tyre_mz_rr REAL, steering_torque REAL,
                -- The force feedback signal of a game whose scale is not proven yet (finalFF in the AC family, FFBTorque in LMU)
                ffb_raw REAL,

                -- Temperatures
                oil_temp REAL,
                water_temp REAL,
                ambient_temp REAL,
                track_temp REAL,
                
                -- Damage
                aero_damage REAL,
                engine_damage REAL,
                crash_state INTEGER,
                
                -- Clutch
                clutch_temp REAL,
                clutch_wear REAL,
                
                -- Pit & Flags
                pit_mode INTEGER,
                pit_schedule INTEGER,
                flag_colour INTEGER,
                flag_reason INTEGER,
                yellow_flag_state INTEGER,
                
                -- DRS/ERS
                drs_state INTEGER,
                ers_mode INTEGER,
                battery_charge REAL,
                electric_motor_state INTEGER,
                brake_migration REAL,
                motor_map INTEGER,
                
                -- Weather
                rain_density REAL,
                snow_density REAL,
                wind_speed REAL,

                -- Wings
                wing_front REAL,
                wing_rear REAL,

                -- Sector benchmarks
                world_fastest_s1 REAL,
                world_fastest_s2 REAL,
                world_fastest_s3 REAL,
                num_sectors INTEGER,

                -- Sync
                synced INTEGER DEFAULT 0,
                FOREIGN KEY (session_id) REFERENCES sessions(id)
            );
            
            CREATE TABLE IF NOT EXISTS lap_times (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER NOT NULL,
                lap_number INTEGER NOT NULL,
                lap_time REAL NOT NULL,
                sector1 REAL,
                sector2 REAL,
                sector3 REAL,
                valid INTEGER DEFAULT 1,
                timestamp TEXT NOT NULL,
                synced INTEGER DEFAULT 0,
                FOREIGN KEY (session_id) REFERENCES sessions(id)
            );
            
            CREATE TABLE IF NOT EXISTS track_layouts (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                track_name TEXT NOT NULL,
                track_variation TEXT,
                track_length REAL,
                corners_json TEXT,
                laps_analyzed INTEGER DEFAULT 0,
                game_version TEXT,
                last_updated TEXT NOT NULL,
                synced INTEGER DEFAULT 0,
                UNIQUE(track_name, track_variation)
            );
            
            CREATE TABLE IF NOT EXISTS corner_passes (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER NOT NULL,
                lap_number INTEGER NOT NULL,
                corner_number INTEGER NOT NULL,
                entry_time REAL,
                apex_time REAL,
                exit_time REAL,
                brake_point_distance REAL,
                max_brake_pressure REAL,
                entry_speed REAL,
                apex_speed REAL,
                exit_speed REAL,
                min_speed REAL,
                trail_braking INTEGER DEFAULT 0,
                throttle_on_apex REAL,
                max_steering REAL,
                entry_gear INTEGER,
                apex_gear INTEGER,
                exit_gear INTEGER,
                screenshot_brake_id TEXT,
                screenshot_turnin_id TEXT,
                screenshot_throttle_id TEXT,
                screenshot_exit_id TEXT,
                timestamp TEXT NOT NULL,
                synced INTEGER DEFAULT 0,
                FOREIGN KEY (session_id) REFERENCES sessions(id)
            );
            
            CREATE INDEX IF NOT EXISTS idx_telemetry_session ON telemetry(session_id);
            CREATE INDEX IF NOT EXISTS idx_telemetry_synced ON telemetry(synced);
            CREATE INDEX IF NOT EXISTS idx_telemetry_lap ON telemetry(session_id, lap);
            CREATE INDEX IF NOT EXISTS idx_laptimes_session ON lap_times(session_id);
            CREATE INDEX IF NOT EXISTS idx_corner_passes_session ON corner_passes(session_id);
            CREATE INDEX IF NOT EXISTS idx_corner_passes_corner ON corner_passes(corner_number);

            CREATE TABLE IF NOT EXISTS coach_settings (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                setting_key TEXT NOT NULL UNIQUE,
                setting_value TEXT,
                updated_at TEXT DEFAULT CURRENT_TIMESTAMP,
                synced INTEGER DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS coaching_translations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                coach TEXT NOT NULL,
                trigger_type TEXT NOT NULL,
                lang TEXT NOT NULL,
                variant_index INTEGER NOT NULL DEFAULT 0,
                response_text TEXT NOT NULL,
                is_static INTEGER DEFAULT 1,
                has_audio INTEGER DEFAULT 0,
                audio_filename TEXT,
                UNIQUE(coach, trigger_type, lang, variant_index)
            );

            CREATE TABLE IF NOT EXISTS pending_telemetry_batches (
                session_id INTEGER PRIMARY KEY,
                server_id INTEGER NOT NULL,
                client_batch_id TEXT NOT NULL,
                row_ids TEXT NOT NULL,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS language_pack_meta (
                lang TEXT PRIMARY KEY,
                version INTEGER NOT NULL DEFAULT 0,
                downloaded_at TEXT,
                audio_count INTEGER DEFAULT 0
            );
        ";

        AddMissingColumns(sql);
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.ExecuteNonQuery();
        EnsureDriftTables();
        EnsureModeTables();
        EnsureCoachTables();
        EnsurePracticeTables();
        EnsureMemoryTables();
        EnsureAiLapTables();
    }

    /// <summary>
    /// Migrate old database schemas to the new expanded format
    /// </summary>
    private void MigrateIfNeeded()
    {
        if (_connection == null) return;

        // v0.9.5: Local rating tables for offline SR + XP calculation
        try
        {
            using var checkCmd = new SQLiteCommand("SELECT id FROM local_driver_ratings LIMIT 0", _connection);
            checkCmd.ExecuteNonQuery();
        }
        catch (SQLiteException)
        {
            System.Diagnostics.Debug.WriteLine("[LocalStore] Creating local_driver_ratings and local_rating_history tables...");
            var ratingsSql = @"
                CREATE TABLE IF NOT EXISTS local_driver_ratings (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    safety_rating REAL NOT NULL DEFAULT 3.0,
                    safety_class TEXT NOT NULL DEFAULT 'B',
                    total_xp INTEGER NOT NULL DEFAULT 0,
                    xp_level TEXT NOT NULL DEFAULT 'Rookie',
                    sessions_completed INTEGER NOT NULL DEFAULT 0,
                    total_laps INTEGER NOT NULL DEFAULT 0,
                    total_drive_time_hours REAL NOT NULL DEFAULT 0,
                    tracks_driven INTEGER NOT NULL DEFAULT 0,
                    cars_driven INTEGER NOT NULL DEFAULT 0,
                    personal_bests_json TEXT,
                    updated_at TEXT DEFAULT CURRENT_TIMESTAMP
                );

                CREATE TABLE IF NOT EXISTS local_rating_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    session_id INTEGER NOT NULL,
                    safety_rating REAL NOT NULL,
                    safety_class TEXT NOT NULL,
                    session_sr REAL NOT NULL,
                    xp_earned INTEGER NOT NULL,
                    total_xp INTEGER NOT NULL,
                    xp_level TEXT NOT NULL,
                    created_at TEXT DEFAULT CURRENT_TIMESTAMP,
                    FOREIGN KEY (session_id) REFERENCES sessions(id)
                );

                CREATE INDEX IF NOT EXISTS idx_rating_history_session ON local_rating_history(session_id);
            ";
            using var cmd = new SQLiteCommand(ratingsSql, _connection);
            cmd.ExecuteNonQuery();
            System.Diagnostics.Debug.WriteLine("[LocalStore] Rating tables created.");
        }
    }

    /// <summary>
    /// An older database gets every column the schema has and its tables lack: the schema is built in memory and the two
    /// compared table by table. Inserts name every column, so one missing column lost every frame of a drive. Tables the
    /// database doesn't have yet are left to the schema, which creates them whole.
    /// </summary>
    private void AddMissingColumns(string schema)
    {
        using var model = new SQLiteConnection("Data Source=:memory:;Version=3;");
        model.Open();
        using (var create = new SQLiteCommand(schema, model)) create.ExecuteNonQuery();

        foreach (var table in Strings(model, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'"))
        {
            var present = Strings(_connection!, $"SELECT name FROM pragma_table_info('{table}')").ToHashSet();
            if (present.Count == 0) continue;

            using var columns = new SQLiteCommand($"SELECT name, type, \"notnull\", dflt_value FROM pragma_table_info('{table}')", model);
            using var reader = columns.ExecuteReader();
            while (reader.Read())
            {
                string name = reader.GetString(0);
                if (present.Contains(name)) continue;
                string definition = reader.GetString(1);
                if (reader.GetInt64(2) != 0) definition += " NOT NULL";
                if (!reader.IsDBNull(3)) definition += " DEFAULT " + reader.GetString(3);
                TryAddColumn(table, name, definition);
            }
        }
    }

    private static List<string> Strings(SQLiteConnection connection, string sql)
    {
        using var cmd = new SQLiteCommand(sql, connection);
        using var reader = cmd.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0));
        return values;
    }

    private void TryAddColumn(string table, string column, string type)
    {
        try
        {
            using var cmd = new SQLiteCommand($"ALTER TABLE {table} ADD COLUMN {column} {type}", _connection);
            cmd.ExecuteNonQuery();
        }
        catch (SQLiteException)
        {
            // Column already exists, ignore
        }
    }

    public int StartSession(string track, string car, string sessionType,
                            string? trackVariation = null, string? carClass = null, float trackLength = 0,
                            string? gameName = null,
                            float? ambientTemp = null, float? trackTemp = null,
                            float? rainDensity = null, float? windSpeed = null)
    {
        if (_connection == null) return 0;

        var sql = @"INSERT INTO sessions (track, track_variation, car, car_class, session_type, track_length, started_at,
                        game_name, weather_ambient_temp, weather_track_temp, weather_rain_density, weather_wind_speed, client_session_id, sync_origin)
                    VALUES (@track, @trackVar, @car, @carClass, @type, @trackLen, @time,
                        @gameName, @ambTemp, @trackTmp, @rain, @wind, @clientSessionId, 'local')";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@clientSessionId", Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("@track", track);
        cmd.Parameters.AddWithValue("@trackVar", trackVariation ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@car", car);
        cmd.Parameters.AddWithValue("@carClass", carClass ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@type", sessionType);
        cmd.Parameters.AddWithValue("@trackLen", trackLength);
        cmd.Parameters.AddWithValue("@time", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@gameName", gameName ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ambTemp", ambientTemp.HasValue ? ambientTemp.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@trackTmp", trackTemp.HasValue ? trackTemp.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@rain", rainDensity.HasValue ? rainDensity.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@wind", windSpeed.HasValue ? windSpeed.Value : DBNull.Value);
        cmd.ExecuteNonQuery();

        _currentSessionId = (int)_connection.LastInsertRowId;
        return _currentSessionId;
    }

    /// <summary>
    /// Update session with car setup data (called on first frame with speed > 5 m/s)
    /// Captures all setup parameters relevant for race engineer analysis
    /// </summary>
    public void UpdateSessionSetup(int sessionId, float brakeBias,
        float tyrePressureFL, float tyrePressureFR, float tyrePressureRL, float tyrePressureRR,
        int antiLock, int tractionControl,
        float wingFront, float wingRear,
        float fuelCapacity, float fuelStart,
        string? compoundFL, string? compoundFR, string? compoundRL, string? compoundRR,
        float rideHeightFL, float rideHeightFR, float rideHeightRL, float rideHeightRR,
        int ersMode, float maxRpm, int numGears)
    {
        if (_connection == null || sessionId == 0) return;

        var sql = @"UPDATE sessions SET
                        setup_brake_bias = @bb,
                        setup_tyre_pressure_fl = @tpfl, setup_tyre_pressure_fr = @tpfr,
                        setup_tyre_pressure_rl = @tprl, setup_tyre_pressure_rr = @tprr,
                        setup_anti_lock = @al, setup_traction_control = @tc,
                        setup_wing_front = @wf, setup_wing_rear = @wr,
                        setup_fuel_capacity = @fc, setup_fuel_start = @fs,
                        setup_tyre_compound_fl = @cfl, setup_tyre_compound_fr = @cfr,
                        setup_tyre_compound_rl = @crl, setup_tyre_compound_rr = @crr,
                        setup_ride_height_fl = @rhfl, setup_ride_height_fr = @rhfr,
                        setup_ride_height_rl = @rhrl, setup_ride_height_rr = @rhrr,
                        setup_ers_mode = @ers, setup_max_rpm = @rpm, setup_num_gears = @gears
                    WHERE id = @id";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@bb", brakeBias);
        cmd.Parameters.AddWithValue("@tpfl", tyrePressureFL);
        cmd.Parameters.AddWithValue("@tpfr", tyrePressureFR);
        cmd.Parameters.AddWithValue("@tprl", tyrePressureRL);
        cmd.Parameters.AddWithValue("@tprr", tyrePressureRR);
        cmd.Parameters.AddWithValue("@al", antiLock);
        cmd.Parameters.AddWithValue("@tc", tractionControl);
        cmd.Parameters.AddWithValue("@wf", wingFront);
        cmd.Parameters.AddWithValue("@wr", wingRear);
        cmd.Parameters.AddWithValue("@fc", fuelCapacity);
        cmd.Parameters.AddWithValue("@fs", fuelStart);
        cmd.Parameters.AddWithValue("@cfl", compoundFL ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@cfr", compoundFR ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@crl", compoundRL ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@crr", compoundRR ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@rhfl", rideHeightFL);
        cmd.Parameters.AddWithValue("@rhfr", rideHeightFR);
        cmd.Parameters.AddWithValue("@rhrl", rideHeightRL);
        cmd.Parameters.AddWithValue("@rhrr", rideHeightRR);
        cmd.Parameters.AddWithValue("@ers", ersMode);
        cmd.Parameters.AddWithValue("@rpm", maxRpm);
        cmd.Parameters.AddWithValue("@gears", numGears);
        cmd.Parameters.AddWithValue("@id", sessionId);
        cmd.ExecuteNonQuery();
        System.Diagnostics.Debug.WriteLine($"[LocalStore] Setup captured for session {sessionId}: bias={brakeBias:F2}, ABS={antiLock}, TC={tractionControl}, wings={wingFront:F1}/{wingRear:F1}, fuel={fuelStart:P0}/{fuelCapacity:F0}L, gears={numGears}");
    }

    public void EndSession()
    {
        if (_connection == null || _currentSessionId == 0) return;

        // Rows held back by a locked database belong to this session: in before the summary and the upload
        TryFlushHeldTelemetry();

        // Compute weather summary from telemetry data before closing
        ComputeWeatherSummary(_currentSessionId);

        var sql = "UPDATE sessions SET ended_at = @time WHERE id = @id";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@time", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@id", _currentSessionId);
        cmd.ExecuteNonQuery();

        _currentSessionId = 0;
    }

    /// <summary>
    /// Compute weather summary statistics from per-frame telemetry data
    /// </summary>
    private void ComputeWeatherSummary(int sessionId)
    {
        if (_connection == null) return;

        try
        {
            var sql = @"SELECT AVG(rain_density), MAX(rain_density),
                               AVG(ambient_temp), MIN(ambient_temp), MAX(ambient_temp),
                               AVG(track_temp), AVG(wind_speed)
                        FROM telemetry WHERE session_id = @id";
            using var cmd = new SQLiteCommand(sql, _connection);
            cmd.Parameters.AddWithValue("@id", sessionId);
            using var reader = cmd.ExecuteReader();

            if (reader.Read() && !reader.IsDBNull(0))
            {
                var updateSql = @"UPDATE sessions SET
                                    weather_avg_rain = @avgRain, weather_max_rain = @maxRain,
                                    weather_avg_ambient_temp = @avgAmb, weather_min_ambient_temp = @minAmb,
                                    weather_max_ambient_temp = @maxAmb,
                                    weather_avg_track_temp = @avgTrack, weather_avg_wind_speed = @avgWind
                                  WHERE id = @id";
                using var updateCmd = new SQLiteCommand(updateSql, _connection);
                updateCmd.Parameters.AddWithValue("@avgRain", reader.GetFloat(0));
                updateCmd.Parameters.AddWithValue("@maxRain", reader.GetFloat(1));
                updateCmd.Parameters.AddWithValue("@avgAmb", reader.GetFloat(2));
                updateCmd.Parameters.AddWithValue("@minAmb", reader.GetFloat(3));
                updateCmd.Parameters.AddWithValue("@maxAmb", reader.GetFloat(4));
                updateCmd.Parameters.AddWithValue("@avgTrack", reader.GetFloat(5));
                updateCmd.Parameters.AddWithValue("@avgWind", reader.GetFloat(6));
                updateCmd.Parameters.AddWithValue("@id", sessionId);
                updateCmd.ExecuteNonQuery();
                System.Diagnostics.Debug.WriteLine($"[LocalStore] Weather summary computed for session {sessionId}");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] Weather summary failed: {ex.Message}");
        }
    }

    private SQLiteCommand? _insertTelemetry;

    // Rows the database could not take yet because another connection held the write lock (bug report #6, 19 October 2026:
    // "database is locked" from SaveTelemetry closed the session with an error box in the middle of a drive). They wait here
    // and go in, oldest first, as soon as the lock is free; past a minute of them the oldest are dropped.
    private readonly List<(TelemetryRecord Record, int SessionId, string Time)> _heldTelemetry = new();
    private DateTime _writerBusyUntil = DateTime.MinValue;
    private const int MaxHeldTelemetry = 1200;
    private static readonly TimeSpan BusyBackOff = TimeSpan.FromSeconds(2);

    /// <summary>Rows dropped because the database stayed locked for more than a minute (since the store was opened).</summary>
    public int TelemetryRowsDropped { get; private set; }

    /// <summary>Where the store reports a locked database and what it did about it (the app's sync.log).</summary>
    public Action<string>? WriteLog { get; set; }

    internal static bool IsBusy(SQLiteException ex)
        => ex.ResultCode is SQLiteErrorCode.Busy or SQLiteErrorCode.Locked
           || (int)ex.ResultCode is 5 or 6 || ((int)ex.ResultCode & 0xFF) is 5 or 6;

    /// <summary>
    /// Save one row of telemetry, on the UI thread, 20 times a second. A locked database (the retention trimming old sessions,
    /// another writer) never throws from here: the row is held and saved with the next ones once the lock is free.
    /// </summary>
    public int SaveTelemetry(TelemetryRecord record)
    {
        if (_connection == null || _currentSessionId == 0) return 0;
        string time = DateTime.UtcNow.ToString("o");
        var now = DateTime.UtcNow;
        if (now < _writerBusyUntil)
        {
            HoldTelemetry(record, time);
            return 0;
        }
        try
        {
            if (_heldTelemetry.Count > 0) FlushHeldTelemetry();
            return InsertTelemetry(record, _currentSessionId, time);
        }
        catch (SQLiteException ex) when (IsBusy(ex))
        {
            bool first = _writerBusyUntil == DateTime.MinValue || now - _writerBusyUntil > TimeSpan.FromSeconds(30);
            _writerBusyUntil = now + BusyBackOff;
            HoldTelemetry(record, time);
            if (first) WriteLog?.Invoke($"database locked ({ex.Message.Split('\n')[0].Trim()}): rows wait in memory ({_heldTelemetry.Count})");
            return 0;
        }
    }

    private void HoldTelemetry(TelemetryRecord record, string time)
    {
        _heldTelemetry.Add((record, _currentSessionId, time));
        if (_heldTelemetry.Count <= MaxHeldTelemetry) return;
        _heldTelemetry.RemoveAt(0);
        if (TelemetryRowsDropped++ == 0) WriteLog?.Invoke("database locked for over a minute: the oldest telemetry rows are dropped");
    }

    /// <summary>The held rows in their own order; stops (keeping the rest) at the first one the database refuses.</summary>
    private void FlushHeldTelemetry()
    {
        int saved = 0;
        try
        {
            foreach (var (record, sessionId, time) in _heldTelemetry)
            {
                InsertTelemetry(record, sessionId, time);
                saved++;
            }
        }
        finally
        {
            _heldTelemetry.RemoveRange(0, saved);
            if (saved > 0 && _heldTelemetry.Count == 0) WriteLog?.Invoke($"database free again: {saved} held rows saved");
        }
    }

    /// <summary>Held rows in if the database lets them; still locked, they wait for the next save.</summary>
    private void TryFlushHeldTelemetry()
    {
        if (_heldTelemetry.Count == 0 || _connection == null) return;
        try { FlushHeldTelemetry(); }
        catch (SQLiteException ex) when (IsBusy(ex)) { _writerBusyUntil = DateTime.UtcNow + BusyBackOff; }
    }

    private int InsertTelemetry(TelemetryRecord record, int sessionId, string time)
    {
        var sql = @"INSERT INTO telemetry
            (session_id, timestamp,
             lap, lap_distance, current_sector, lap_invalidated, position, tyres_out, track_limits_json,
             lap_time, sector1_time, sector2_time, sector3_time, split_ahead, split_behind,
             throttle, brake, steering, clutch, handbrake,
             speed, rpm, gear, boost_amount, engine_torque, turbo_boost, brake_bias,
             fuel_level,
             local_accel_x, local_accel_y, local_accel_z,
             orientation_x, orientation_y, orientation_z,
             world_pos_x, world_pos_y, world_pos_z,
             angular_vel_x, angular_vel_y, angular_vel_z,
             local_vel_x, local_vel_y, local_vel_z,
             tyre_temp_fl, tyre_temp_fr, tyre_temp_rl, tyre_temp_rr,
             tyre_temp_left_fl, tyre_temp_left_fr, tyre_temp_left_rl, tyre_temp_left_rr,
             tyre_temp_center_fl, tyre_temp_center_fr, tyre_temp_center_rl, tyre_temp_center_rr,
             tyre_temp_right_fl, tyre_temp_right_fr, tyre_temp_right_rl, tyre_temp_right_rr,
             tyre_wear_fl, tyre_wear_fr, tyre_wear_rl, tyre_wear_rr,
             tyre_pressure_fl, tyre_pressure_fr, tyre_pressure_rl, tyre_pressure_rr,
             brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr,
             brake_damage_fl, brake_damage_fr, brake_damage_rl, brake_damage_rr,
             suspension_damage_fl, suspension_damage_fr, suspension_damage_rl, suspension_damage_rr,
             suspension_travel_fl, suspension_travel_fr, suspension_travel_rl, suspension_travel_rr,
             ride_height_fl, ride_height_fr, ride_height_rl, ride_height_rr,
             tyre_rps_fl, tyre_rps_fr, tyre_rps_rl, tyre_rps_rr,
             terrain_fl, terrain_fr, terrain_rl, terrain_rr,
             tyre_tread_temp_fl, tyre_tread_temp_fr, tyre_tread_temp_rl, tyre_tread_temp_rr,
             tyre_layer_temp_fl, tyre_layer_temp_fr, tyre_layer_temp_rl, tyre_layer_temp_rr,
             tyre_carcass_temp_fl, tyre_carcass_temp_fr, tyre_carcass_temp_rl, tyre_carcass_temp_rr,
             tyre_rim_temp_fl, tyre_rim_temp_fr, tyre_rim_temp_rl, tyre_rim_temp_rr,
             tyre_air_temp_fl, tyre_air_temp_fr, tyre_air_temp_rl, tyre_air_temp_rr,
             tyre_height_fl, tyre_height_fr, tyre_height_rl, tyre_height_rr,
             wheel_pos_y_fl, wheel_pos_y_fr, wheel_pos_y_rl, wheel_pos_y_rr,
             tyre_slip_angle_fl, tyre_slip_angle_fr, tyre_slip_angle_rl, tyre_slip_angle_rr,
             tyre_load_fl, tyre_load_fr, tyre_load_rl, tyre_load_rr,
             tyre_camber_fl, tyre_camber_fr, tyre_camber_rl, tyre_camber_rr,
             tyre_mz_fl, tyre_mz_fr, tyre_mz_rl, tyre_mz_rr, steering_torque, ffb_raw,
             oil_temp, water_temp, ambient_temp, track_temp,
             aero_damage, engine_damage, crash_state,
             clutch_temp, clutch_wear,
             pit_mode, pit_schedule, flag_colour, flag_reason, yellow_flag_state,
             drs_state, ers_mode, battery_charge, electric_motor_state, brake_migration, motor_map,
             rain_density, snow_density, wind_speed,
             wing_front, wing_rear,
             world_fastest_s1, world_fastest_s2, world_fastest_s3, num_sectors)
            VALUES
            (@session, @time,
             @lap, @dist, @sector, @invalid, @pos, @tyresOut, @trackLimits,
             @laptime, @s1, @s2, @s3, @splitAhead, @splitBehind,
             @throttle, @brake, @steering, @clutch, @handbrake,
             @speed, @rpm, @gear, @boost, @torque, @turbo, @brakeBias,
             @fuel,
             @lax, @lay, @laz,
             @ox, @oy, @oz,
             @wpx, @wpy, @wpz,
             @avx, @avy, @avz,
             @lvx, @lvy, @lvz,
             @ttfl, @ttfr, @ttrl, @ttrr,
             @ttlfl, @ttlfr, @ttlrl, @ttlrr,
             @ttcfl, @ttcfr, @ttcrl, @ttcrr,
             @ttrfl, @ttrfr, @ttrrl, @ttrrr,
             @twfl, @twfr, @twrl, @twrr,
             @tpfl, @tpfr, @tprl, @tprr,
             @btfl, @btfr, @btrl, @btrr,
             @bdfl, @bdfr, @bdrl, @bdrr,
             @sdfl, @sdfr, @sdrl, @sdrr,
             @stfl, @stfr, @strl, @strr,
             @rhfl, @rhfr, @rhrl, @rhrr,
             @rpsfl, @rpsfr, @rpsrl, @rpsrr,
             @terfl, @terfr, @terrl, @terrr,
             @trdfl, @trdfr, @trdrl, @trdrr,
             @tlyfl, @tlyfr, @tlyrl, @tlyrr,
             @tcrfl, @tcrfr, @tcrrl, @tcrrr,
             @trmfl, @trmfr, @trmrl, @trmrr,
             @taifl, @taifr, @tairl, @tairr,
             @thfl, @thfr, @thrl, @thrr,
             @wpyfl, @wpyfr, @wpyrl, @wpyrr,
             @tsafl, @tsafr, @tsarl, @tsarr,
             @tldfl, @tldfr, @tldrl, @tldrr,
             @tcbfl, @tcbfr, @tcbrl, @tcbrr,
             @tmzfl, @tmzfr, @tmzrl, @tmzrr, @steerTq, @ffbRaw,
             @oilT, @waterT, @ambT, @trackT,
             @aeroDmg, @engDmg, @crash,
             @clutchT, @clutchW,
             @pitMode, @pitSched, @flagCol, @flagReason, @yflag,
             @drs, @ers, @battery, @motor, @migration, @motorMap,
             @rain, @snow, @wind,
             @wingF, @wingR,
             @wfs1, @wfs2, @wfs3, @numSec)";
        
        // One command for the whole session, prepared once: parsing this 150-column insert on every row cost as much as
        // writing it (17 October 2026). Made again for another connection (a re-initialised store).
        if (_insertTelemetry?.Connection != _connection)
        {
            _insertTelemetry?.Dispose();
            // A second at most on a locked database (the default is 30): this runs on the UI thread, the row can wait instead.
            _insertTelemetry = new SQLiteCommand(sql, _connection) { CommandTimeout = 1 };
        }
        var cmd = _insertTelemetry;
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@session", sessionId);
        cmd.Parameters.AddWithValue("@time", time);
        cmd.Parameters.AddWithValue("@tyresOut", record.TyresOut is >= 0 and <= 4 ? record.TyresOut : DBNull.Value);
        cmd.Parameters.AddWithValue("@trackLimits", record.TrackLimitsJson ?? (object)DBNull.Value);
        
        // Position & Lap
        cmd.Parameters.AddWithValue("@lap", record.Lap);
        cmd.Parameters.AddWithValue("@dist", record.LapDistance);
        cmd.Parameters.AddWithValue("@sector", record.CurrentSector);
        cmd.Parameters.AddWithValue("@invalid", record.LapInvalidated ? 1 : 0);
        cmd.Parameters.AddWithValue("@pos", record.Position);
        
        // Timing
        cmd.Parameters.AddWithValue("@laptime", record.LapTime);
        cmd.Parameters.AddWithValue("@s1", record.Sector1Time);
        cmd.Parameters.AddWithValue("@s2", record.Sector2Time);
        cmd.Parameters.AddWithValue("@s3", record.Sector3Time);
        cmd.Parameters.AddWithValue("@splitAhead", record.SplitAhead);
        cmd.Parameters.AddWithValue("@splitBehind", record.SplitBehind);
        
        // Inputs
        cmd.Parameters.AddWithValue("@throttle", record.Throttle);
        cmd.Parameters.AddWithValue("@brake", record.Brake);
        cmd.Parameters.AddWithValue("@steering", record.Steering);
        cmd.Parameters.AddWithValue("@clutch", record.Clutch);
        cmd.Parameters.AddWithValue("@handbrake", record.Handbrake);
        
        // Car State
        cmd.Parameters.AddWithValue("@speed", record.Speed);
        cmd.Parameters.AddWithValue("@rpm", record.Rpm);
        cmd.Parameters.AddWithValue("@gear", record.Gear);
        cmd.Parameters.AddWithValue("@boost", record.BoostAmount);
        cmd.Parameters.AddWithValue("@torque", record.EngineTorque);
        cmd.Parameters.AddWithValue("@turbo", record.TurboBoost);
        cmd.Parameters.AddWithValue("@brakeBias", record.BrakeBias);
        
        // Fuel
        cmd.Parameters.AddWithValue("@fuel", record.FuelLevel);
        
        // G-forces / Motion
        AddFloat3(cmd, "@lax", "@lay", "@laz", record.LocalAcceleration);
        AddFloat3(cmd, "@ox", "@oy", "@oz", record.Orientation);
        AddFloat3(cmd, "@wpx", "@wpy", "@wpz", record.WorldPosition);
        AddFloat3(cmd, "@avx", "@avy", "@avz", record.AngularVelocity);
        AddFloat3(cmd, "@lvx", "@lvy", "@lvz", record.LocalVelocity);
        
        // Tyres (all 4-element arrays)
        AddFloat4(cmd, "@ttfl", "@ttfr", "@ttrl", "@ttrr", record.TyreTemp);
        AddFloat4(cmd, "@ttlfl", "@ttlfr", "@ttlrl", "@ttlrr", record.TyreTempLeft);
        AddFloat4(cmd, "@ttcfl", "@ttcfr", "@ttcrl", "@ttcrr", record.TyreTempCenter);
        AddFloat4(cmd, "@ttrfl", "@ttrfr", "@ttrrl", "@ttrrr", record.TyreTempRight);
        AddFloat4(cmd, "@twfl", "@twfr", "@twrl", "@twrr", record.TyreWear);
        AddFloat4(cmd, "@tpfl", "@tpfr", "@tprl", "@tprr", record.TyrePressure);
        AddFloat4(cmd, "@btfl", "@btfr", "@btrl", "@btrr", record.BrakeTemp);
        AddFloat4(cmd, "@bdfl", "@bdfr", "@bdrl", "@bdrr", record.BrakeDamage);
        AddFloat4(cmd, "@sdfl", "@sdfr", "@sdrl", "@sdrr", record.SuspensionDamage);
        AddFloat4(cmd, "@stfl", "@stfr", "@strl", "@strr", record.SuspensionTravel);
        AddFloat4(cmd, "@rhfl", "@rhfr", "@rhrl", "@rhrr", record.RideHeight);
        AddFloat4(cmd, "@rpsfl", "@rpsfr", "@rpsrl", "@rpsrr", record.TyreRPS);
        
        // Terrain (int array)
        cmd.Parameters.AddWithValue("@terfl", record.Terrain?.Length > 0 ? (int)record.Terrain[0] : 0);
        cmd.Parameters.AddWithValue("@terfr", record.Terrain?.Length > 1 ? (int)record.Terrain[1] : 0);
        cmd.Parameters.AddWithValue("@terrl", record.Terrain?.Length > 2 ? (int)record.Terrain[2] : 0);
        cmd.Parameters.AddWithValue("@terrr", record.Terrain?.Length > 3 ? (int)record.Terrain[3] : 0);

        // Detailed tyre temps
        AddFloat4(cmd, "@trdfl", "@trdfr", "@trdrl", "@trdrr", record.TyreTreadTemp);
        AddFloat4(cmd, "@tlyfl", "@tlyfr", "@tlyrl", "@tlyrr", record.TyreLayerTemp);
        AddFloat4(cmd, "@tcrfl", "@tcrfr", "@tcrrl", "@tcrrr", record.TyreCarcassTemp);
        AddFloat4(cmd, "@trmfl", "@trmfr", "@trmrl", "@trmrr", record.TyreRimTemp);
        AddFloat4(cmd, "@taifl", "@taifr", "@tairl", "@tairr", record.TyreAirTemp);
        AddFloat4(cmd, "@thfl", "@thfr", "@thrl", "@thrr", record.TyreHeight);
        AddFloat4(cmd, "@wpyfl", "@wpyfr", "@wpyrl", "@wpyrr", record.WheelPosY);
        AddFloat4OrNull(cmd, "@tsafl", "@tsafr", "@tsarl", "@tsarr", record.TyreSlipAngle);
        AddFloat4OrNull(cmd, "@tldfl", "@tldfr", "@tldrl", "@tldrr", record.TyreLoad);
        AddFloat4OrNull(cmd, "@tcbfl", "@tcbfr", "@tcbrl", "@tcbrr", record.TyreCamber);
        AddFloat4OrNull(cmd, "@tmzfl", "@tmzfr", "@tmzrl", "@tmzrr", record.TyreAligningTorque);
        cmd.Parameters.AddWithValue("@steerTq", float.IsFinite(record.SteeringShaftTorque) ? record.SteeringShaftTorque : DBNull.Value);
        cmd.Parameters.AddWithValue("@ffbRaw", float.IsFinite(record.SteeringForceRaw) ? record.SteeringForceRaw : DBNull.Value);

        // Temperatures
        cmd.Parameters.AddWithValue("@oilT", record.OilTemp);
        cmd.Parameters.AddWithValue("@waterT", record.WaterTemp);
        cmd.Parameters.AddWithValue("@ambT", record.AmbientTemp);
        cmd.Parameters.AddWithValue("@trackT", record.TrackTemp);
        
        // Damage
        cmd.Parameters.AddWithValue("@aeroDmg", record.AeroDamage);
        cmd.Parameters.AddWithValue("@engDmg", record.EngineDamage);
        cmd.Parameters.AddWithValue("@crash", record.CrashState);
        
        // Clutch
        cmd.Parameters.AddWithValue("@clutchT", record.ClutchTemp);
        cmd.Parameters.AddWithValue("@clutchW", record.ClutchWear);
        
        // Pit & Flags
        cmd.Parameters.AddWithValue("@pitMode", record.PitMode);
        cmd.Parameters.AddWithValue("@pitSched", record.PitSchedule);
        cmd.Parameters.AddWithValue("@flagCol", record.FlagColour);
        cmd.Parameters.AddWithValue("@flagReason", record.FlagReason);
        cmd.Parameters.AddWithValue("@yflag", record.YellowFlagState);
        
        // DRS/ERS
        cmd.Parameters.AddWithValue("@drs", record.DrsState);
        cmd.Parameters.AddWithValue("@ers", record.ErsMode);
        cmd.Parameters.AddWithValue("@battery", record.BatteryCharge < 0 ? DBNull.Value : record.BatteryCharge);
        cmd.Parameters.AddWithValue("@motor", record.ElectricMotorState);
        cmd.Parameters.AddWithValue("@migration", record.BrakeMigration < 0 ? DBNull.Value : record.BrakeMigration);
        cmd.Parameters.AddWithValue("@motorMap", record.MotorMap < 0 ? DBNull.Value : record.MotorMap);
        
        // Weather
        cmd.Parameters.AddWithValue("@rain", record.RainDensity);
        cmd.Parameters.AddWithValue("@snow", record.SnowDensity);
        cmd.Parameters.AddWithValue("@wind", record.WindSpeed);

        // Wings
        cmd.Parameters.AddWithValue("@wingF", record.WingFront);
        cmd.Parameters.AddWithValue("@wingR", record.WingRear);

        // Sector benchmarks
        cmd.Parameters.AddWithValue("@wfs1", record.WorldFastestS1);
        cmd.Parameters.AddWithValue("@wfs2", record.WorldFastestS2);
        cmd.Parameters.AddWithValue("@wfs3", record.WorldFastestS3);
        cmd.Parameters.AddWithValue("@numSec", record.NumSectors);

        cmd.ExecuteNonQuery();
        TotalRecords++;
        return (int)_connection.LastInsertRowId;
    }

    private static void AddFloat3(SQLiteCommand cmd, string p1, string p2, string p3, float[]? arr)
    {
        cmd.Parameters.AddWithValue(p1, arr?.Length > 0 ? arr[0] : 0f);
        cmd.Parameters.AddWithValue(p2, arr?.Length > 1 ? arr[1] : 0f);
        cmd.Parameters.AddWithValue(p3, arr?.Length > 2 ? arr[2] : 0f);
    }

    private static void AddFloat4(SQLiteCommand cmd, string p1, string p2, string p3, string p4, float[]? arr)
    {
        cmd.Parameters.AddWithValue(p1, arr?.Length > 0 ? arr[0] : 0f);
        cmd.Parameters.AddWithValue(p2, arr?.Length > 1 ? arr[1] : 0f);
        cmd.Parameters.AddWithValue(p3, arr?.Length > 2 ? arr[2] : 0f);
        cmd.Parameters.AddWithValue(p4, arr?.Length > 3 ? arr[3] : 0f);
    }

    /// <summary>NULL for a channel the game does not give, so "not given" stays apart from a real zero.</summary>
    private static void AddFloat4OrNull(SQLiteCommand cmd, string p1, string p2, string p3, string p4, float[]? arr)
    {
        object V(int i) => arr is { Length: 4 } && float.IsFinite(arr[i]) ? arr[i] : DBNull.Value;
        cmd.Parameters.AddWithValue(p1, V(0));
        cmd.Parameters.AddWithValue(p2, V(1));
        cmd.Parameters.AddWithValue(p3, V(2));
        cmd.Parameters.AddWithValue(p4, V(3));
    }

    public void SaveLapTime(int lapNumber, float lapTime, float? s1, float? s2, float? s3, bool valid)
    {
        if (_connection == null || _currentSessionId == 0) return;
        
        var sql = @"INSERT INTO lap_times 
            (session_id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp)
            VALUES (@session, @lap, @time, @s1, @s2, @s3, @valid, @ts)";
        
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@session", _currentSessionId);
        cmd.Parameters.AddWithValue("@lap", lapNumber);
        cmd.Parameters.AddWithValue("@time", lapTime);
        cmd.Parameters.AddWithValue("@s1", s1.HasValue ? s1.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@s2", s2.HasValue ? s2.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@s3", s3.HasValue ? s3.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@valid", valid ? 1 : 0);
        cmd.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    #region Sync Methods
    
    public List<SyncSession> GetUnsyncedSessions()
    {
        var sessions = new List<SyncSession>();
        if (_connection == null) return sessions;

        EnsureClientSessionIds();
        var sql = @"SELECT id, track, car, session_type, started_at, ended_at,
                        track_variation, car_class, track_length, game_name,
                        setup_brake_bias, setup_tyre_pressure_fl, setup_tyre_pressure_fr,
                        setup_tyre_pressure_rl, setup_tyre_pressure_rr,
                        setup_anti_lock, setup_traction_control,
                        setup_wing_front, setup_wing_rear,
                        setup_fuel_capacity, setup_fuel_start,
                        setup_tyre_compound_fl, setup_tyre_compound_fr,
                        setup_tyre_compound_rl, setup_tyre_compound_rr,
                        setup_ride_height_fl, setup_ride_height_fr,
                        setup_ride_height_rl, setup_ride_height_rr,
                        setup_ers_mode, setup_max_rpm, setup_num_gears,
                        weather_ambient_temp, weather_track_temp, weather_rain_density, weather_wind_speed,
                        weather_avg_rain, weather_max_rain,
                        weather_avg_ambient_temp, weather_min_ambient_temp, weather_max_ambient_temp,
                        weather_avg_track_temp, weather_avg_wind_speed, client_session_id
                    FROM sessions WHERE synced = 0 AND server_id IS NULL";
        using var cmd = new SQLiteCommand(sql, _connection);
        using var reader = cmd.ExecuteReader();

        while (reader.Read())
        {
            sessions.Add(new SyncSession
            {
                LocalId = reader.GetInt32(0),
                ClientSessionId = reader.GetString(43),
                Track = reader.GetString(1),
                Car = reader.GetString(2),
                SessionType = reader.GetString(3),
                StartedAt = reader.GetString(4),
                EndedAt = reader.IsDBNull(5) ? null : reader.GetString(5),
                TrackVariation = reader.IsDBNull(6) ? null : reader.GetString(6),
                CarClass = reader.IsDBNull(7) ? null : reader.GetString(7),
                TrackLength = GetFloat(reader, 8),
                GameName = reader.IsDBNull(9) ? null : reader.GetString(9),
                // Setup (basic)
                SetupBrakeBias = GetFloat(reader, 10),
                SetupTyrePressureFL = GetFloat(reader, 11),
                SetupTyrePressureFR = GetFloat(reader, 12),
                SetupTyrePressureRL = GetFloat(reader, 13),
                SetupTyrePressureRR = GetFloat(reader, 14),
                SetupAntiLock = GetInt(reader, 15),
                SetupTractionControl = GetInt(reader, 16),
                // Setup (extended)
                SetupWingFront = GetFloat(reader, 17),
                SetupWingRear = GetFloat(reader, 18),
                SetupFuelCapacity = GetFloat(reader, 19),
                SetupFuelStart = GetFloat(reader, 20),
                SetupTyreCompoundFL = reader.IsDBNull(21) ? null : reader.GetString(21),
                SetupTyreCompoundFR = reader.IsDBNull(22) ? null : reader.GetString(22),
                SetupTyreCompoundRL = reader.IsDBNull(23) ? null : reader.GetString(23),
                SetupTyreCompoundRR = reader.IsDBNull(24) ? null : reader.GetString(24),
                SetupRideHeightFL = GetFloat(reader, 25),
                SetupRideHeightFR = GetFloat(reader, 26),
                SetupRideHeightRL = GetFloat(reader, 27),
                SetupRideHeightRR = GetFloat(reader, 28),
                SetupErsMode = GetInt(reader, 29),
                SetupMaxRpm = GetFloat(reader, 30),
                SetupNumGears = GetInt(reader, 31),
                // Weather
                WeatherAmbientTemp = GetFloat(reader, 32),
                WeatherTrackTemp = GetFloat(reader, 33),
                WeatherRainDensity = GetFloat(reader, 34),
                WeatherWindSpeed = GetFloat(reader, 35),
                WeatherAvgRain = GetFloat(reader, 36),
                WeatherMaxRain = GetFloat(reader, 37),
                WeatherAvgAmbientTemp = GetFloat(reader, 38),
                WeatherMinAmbientTemp = GetFloat(reader, 39),
                WeatherMaxAmbientTemp = GetFloat(reader, 40),
                WeatherAvgTrackTemp = GetFloat(reader, 41),
                WeatherAvgWindSpeed = GetFloat(reader, 42),
            });
        }
        return sessions;
    }
    
    public List<(int LocalId, int ServerId, string Track)> GetPartialSyncedSessions()
    {
        var sessions = new List<(int LocalId, int ServerId, string Track)>();
        if (_connection == null) return sessions;

        // Sessions that have a server_id (already created on server) but still have unsynced telemetry. Through the index on
        // synced: the EXISTS per session it used to be walked every telemetry row of every uploaded session, 1.4 s on 1.7
        // million rows, on the UI thread and three times per sync (2 October 2026). Now about 5 ms.
        var sql = @"SELECT s.id, s.server_id, s.track FROM sessions s
                    WHERE s.server_id IS NOT NULL
                    AND (s.id IN (SELECT t.session_id FROM telemetry t WHERE t.synced = 0)
                         OR s.id IN (SELECT session_id FROM pending_telemetry_batches))";
        using var cmd = new SQLiteCommand(sql, _connection);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            sessions.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)));
        }
        return sessions;
    }

    public List<SyncTelemetry> GetUnsyncedTelemetry(int sessionId, int batchSize = 5000)
    {
        var records = new List<SyncTelemetry>();
        if (_connection == null) return records;
        
        // Query all telemetry fields for full sync to server
        var sql = @"SELECT id, timestamp,
                    lap, lap_distance, current_sector, lap_invalidated, position,
                    lap_time, sector1_time, sector2_time, sector3_time, split_ahead, split_behind,
                    throttle, brake, steering, clutch, handbrake,
                    speed, rpm, gear, boost_amount, engine_torque, turbo_boost, brake_bias,
                    fuel_level,
                    local_accel_x, local_accel_y, local_accel_z,
                    orientation_x, orientation_y, orientation_z,
                    world_pos_x, world_pos_y, world_pos_z,
                    angular_vel_x, angular_vel_y, angular_vel_z,
                    local_vel_x, local_vel_y, local_vel_z,
                    tyre_temp_fl, tyre_temp_fr, tyre_temp_rl, tyre_temp_rr,
                    tyre_temp_left_fl, tyre_temp_left_fr, tyre_temp_left_rl, tyre_temp_left_rr,
                    tyre_temp_center_fl, tyre_temp_center_fr, tyre_temp_center_rl, tyre_temp_center_rr,
                    tyre_temp_right_fl, tyre_temp_right_fr, tyre_temp_right_rl, tyre_temp_right_rr,
                    tyre_wear_fl, tyre_wear_fr, tyre_wear_rl, tyre_wear_rr,
                    tyre_pressure_fl, tyre_pressure_fr, tyre_pressure_rl, tyre_pressure_rr,
                    brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr,
                    brake_damage_fl, brake_damage_fr, brake_damage_rl, brake_damage_rr,
                    suspension_damage_fl, suspension_damage_fr, suspension_damage_rl, suspension_damage_rr,
                    suspension_travel_fl, suspension_travel_fr, suspension_travel_rl, suspension_travel_rr,
                    ride_height_fl, ride_height_fr, ride_height_rl, ride_height_rr,
                    tyre_rps_fl, tyre_rps_fr, tyre_rps_rl, tyre_rps_rr,
                    terrain_fl, terrain_fr, terrain_rl, terrain_rr,
                    tyre_tread_temp_fl, tyre_tread_temp_fr, tyre_tread_temp_rl, tyre_tread_temp_rr,
                    tyre_layer_temp_fl, tyre_layer_temp_fr, tyre_layer_temp_rl, tyre_layer_temp_rr,
                    tyre_carcass_temp_fl, tyre_carcass_temp_fr, tyre_carcass_temp_rl, tyre_carcass_temp_rr,
                    tyre_rim_temp_fl, tyre_rim_temp_fr, tyre_rim_temp_rl, tyre_rim_temp_rr,
                    tyre_air_temp_fl, tyre_air_temp_fr, tyre_air_temp_rl, tyre_air_temp_rr,
                    tyre_height_fl, tyre_height_fr, tyre_height_rl, tyre_height_rr,
                    wheel_pos_y_fl, wheel_pos_y_fr, wheel_pos_y_rl, wheel_pos_y_rr,
                    oil_temp, water_temp, ambient_temp, track_temp,
                    aero_damage, engine_damage, crash_state,
                    clutch_temp, clutch_wear,
                    pit_mode, pit_schedule, flag_colour, flag_reason, yellow_flag_state,
                    drs_state, ers_mode,
                    rain_density, snow_density, wind_speed,
                    wing_front, wing_rear,
                    world_fastest_s1, world_fastest_s2, world_fastest_s3, num_sectors,
                    tyres_out
                    FROM telemetry WHERE session_id = @session AND synced = 0 ORDER BY id LIMIT @limit";
        
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@session", sessionId);
        cmd.Parameters.AddWithValue("@limit", batchSize);
        using var reader = cmd.ExecuteReader();
        
        while (reader.Read())
        {
            var i = 0;
            records.Add(new SyncTelemetry
            {
                LocalId = reader.GetInt32(i++),
                Timestamp = reader.GetString(i++),
                // Position & Lap
                Lap = GetInt(reader, i++),
                LapDistance = GetFloat(reader, i++),
                CurrentSector = GetInt(reader, i++),
                LapInvalidated = GetInt(reader, i++),
                Position = GetInt(reader, i++),
                // Timing
                LapTime = GetFloat(reader, i++),
                Sector1Time = GetFloat(reader, i++),
                Sector2Time = GetFloat(reader, i++),
                Sector3Time = GetFloat(reader, i++),
                SplitAhead = GetFloat(reader, i++),
                SplitBehind = GetFloat(reader, i++),
                // Inputs
                Throttle = GetFloat(reader, i++),
                Brake = GetFloat(reader, i++),
                Steering = GetFloat(reader, i++),
                Clutch = GetFloat(reader, i++),
                Handbrake = GetFloat(reader, i++),
                // Car State
                Speed = GetFloat(reader, i++),
                Rpm = GetFloat(reader, i++),
                Gear = GetInt(reader, i++),
                BoostAmount = GetFloat(reader, i++),
                EngineTorque = GetFloat(reader, i++),
                TurboBoost = GetFloat(reader, i++),
                BrakeBias = GetFloat(reader, i++),
                // Fuel
                FuelLevel = GetFloat(reader, i++),
                // G-forces
                LocalAccelX = GetFloat(reader, i++),
                LocalAccelY = GetFloat(reader, i++),
                LocalAccelZ = GetFloat(reader, i++),
                OrientationX = GetFloat(reader, i++),
                OrientationY = GetFloat(reader, i++),
                OrientationZ = GetFloat(reader, i++),
                WorldPosX = GetFloat(reader, i++),
                WorldPosY = GetFloat(reader, i++),
                WorldPosZ = GetFloat(reader, i++),
                AngularVelX = GetFloat(reader, i++),
                AngularVelY = GetFloat(reader, i++),
                AngularVelZ = GetFloat(reader, i++),
                LocalVelX = GetFloat(reader, i++),
                LocalVelY = GetFloat(reader, i++),
                LocalVelZ = GetFloat(reader, i++),
                // Tyres
                TyreTempFl = GetFloat(reader, i++),
                TyreTempFr = GetFloat(reader, i++),
                TyreTempRl = GetFloat(reader, i++),
                TyreTempRr = GetFloat(reader, i++),
                TyreTempLeftFl = GetFloat(reader, i++),
                TyreTempLeftFr = GetFloat(reader, i++),
                TyreTempLeftRl = GetFloat(reader, i++),
                TyreTempLeftRr = GetFloat(reader, i++),
                TyreTempCenterFl = GetFloat(reader, i++),
                TyreTempCenterFr = GetFloat(reader, i++),
                TyreTempCenterRl = GetFloat(reader, i++),
                TyreTempCenterRr = GetFloat(reader, i++),
                TyreTempRightFl = GetFloat(reader, i++),
                TyreTempRightFr = GetFloat(reader, i++),
                TyreTempRightRl = GetFloat(reader, i++),
                TyreTempRightRr = GetFloat(reader, i++),
                TyreWearFl = GetFloat(reader, i++),
                TyreWearFr = GetFloat(reader, i++),
                TyreWearRl = GetFloat(reader, i++),
                TyreWearRr = GetFloat(reader, i++),
                TyrePressureFl = GetFloat(reader, i++),
                TyrePressureFr = GetFloat(reader, i++),
                TyrePressureRl = GetFloat(reader, i++),
                TyrePressureRr = GetFloat(reader, i++),
                BrakeTempFl = GetFloat(reader, i++),
                BrakeTempFr = GetFloat(reader, i++),
                BrakeTempRl = GetFloat(reader, i++),
                BrakeTempRr = GetFloat(reader, i++),
                BrakeDamageFl = GetFloat(reader, i++),
                BrakeDamageFr = GetFloat(reader, i++),
                BrakeDamageRl = GetFloat(reader, i++),
                BrakeDamageRr = GetFloat(reader, i++),
                SuspensionDamageFl = GetFloat(reader, i++),
                SuspensionDamageFr = GetFloat(reader, i++),
                SuspensionDamageRl = GetFloat(reader, i++),
                SuspensionDamageRr = GetFloat(reader, i++),
                SuspensionTravelFl = GetFloat(reader, i++),
                SuspensionTravelFr = GetFloat(reader, i++),
                SuspensionTravelRl = GetFloat(reader, i++),
                SuspensionTravelRr = GetFloat(reader, i++),
                RideHeightFl = GetFloat(reader, i++),
                RideHeightFr = GetFloat(reader, i++),
                RideHeightRl = GetFloat(reader, i++),
                RideHeightRr = GetFloat(reader, i++),
                TyreRpsFl = GetFloat(reader, i++),
                TyreRpsFr = GetFloat(reader, i++),
                TyreRpsRl = GetFloat(reader, i++),
                TyreRpsRr = GetFloat(reader, i++),
                TerrainFl = GetInt(reader, i++),
                TerrainFr = GetInt(reader, i++),
                TerrainRl = GetInt(reader, i++),
                TerrainRr = GetInt(reader, i++),
                // Detailed tyre temps
                TyreTreadTempFl = GetFloat(reader, i++), TyreTreadTempFr = GetFloat(reader, i++),
                TyreTreadTempRl = GetFloat(reader, i++), TyreTreadTempRr = GetFloat(reader, i++),
                TyreLayerTempFl = GetFloat(reader, i++), TyreLayerTempFr = GetFloat(reader, i++),
                TyreLayerTempRl = GetFloat(reader, i++), TyreLayerTempRr = GetFloat(reader, i++),
                TyreCarcassTempFl = GetFloat(reader, i++), TyreCarcassTempFr = GetFloat(reader, i++),
                TyreCarcassTempRl = GetFloat(reader, i++), TyreCarcassTempRr = GetFloat(reader, i++),
                TyreRimTempFl = GetFloat(reader, i++), TyreRimTempFr = GetFloat(reader, i++),
                TyreRimTempRl = GetFloat(reader, i++), TyreRimTempRr = GetFloat(reader, i++),
                TyreAirTempFl = GetFloat(reader, i++), TyreAirTempFr = GetFloat(reader, i++),
                TyreAirTempRl = GetFloat(reader, i++), TyreAirTempRr = GetFloat(reader, i++),
                TyreHeightFl = GetFloat(reader, i++), TyreHeightFr = GetFloat(reader, i++),
                TyreHeightRl = GetFloat(reader, i++), TyreHeightRr = GetFloat(reader, i++),
                WheelPosYFl = GetFloat(reader, i++), WheelPosYFr = GetFloat(reader, i++),
                WheelPosYRl = GetFloat(reader, i++), WheelPosYRr = GetFloat(reader, i++),
                // Temperatures
                OilTemp = GetFloat(reader, i++),
                WaterTemp = GetFloat(reader, i++),
                AmbientTemp = GetFloat(reader, i++),
                TrackTemp = GetFloat(reader, i++),
                // Damage
                AeroDamage = GetFloat(reader, i++),
                EngineDamage = GetFloat(reader, i++),
                CrashState = GetInt(reader, i++),
                // Clutch
                ClutchTemp = GetFloat(reader, i++),
                ClutchWear = GetFloat(reader, i++),
                // Pit & Flags
                PitMode = GetInt(reader, i++),
                PitSchedule = GetInt(reader, i++),
                FlagColour = GetInt(reader, i++),
                FlagReason = GetInt(reader, i++),
                YellowFlagState = GetInt(reader, i++),
                // DRS/ERS
                DrsState = GetInt(reader, i++),
                ErsMode = GetInt(reader, i++),
                // Weather
                RainDensity = GetFloat(reader, i++),
                SnowDensity = GetFloat(reader, i++),
                WindSpeed = GetFloat(reader, i++),
                // Wings
                WingFront = GetFloat(reader, i++),
                WingRear = GetFloat(reader, i++),
                // Sector benchmarks
                WorldFastestS1 = GetFloat(reader, i++),
                WorldFastestS2 = GetFloat(reader, i++),
                WorldFastestS3 = GetFloat(reader, i++),
                NumSectors = GetInt(reader, i++),
                TyresOut = reader.IsDBNull(i) ? null : reader.GetInt32(i),
            });
        }
        return records;
    }
    
    /// <summary>
    /// A stored number, 0 when there is none or it is not finite. SQLite keeps an infinity the game or a sum gave, and JSON
    /// has no way to write it: the serializer throws, the batch fails, and it fails again at every sync, so that session's
    /// telemetry never reaches the server. (17 Oct 2026: one player's 39 sessions arrived with their laps and without a single
    /// frame; the cause on that PC is not known, this is one way it happens.)
    /// </summary>
    private static float GetFloat(SQLiteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return 0f;
        float value = reader.GetFloat(ordinal);
        return float.IsFinite(value) ? value : 0f;
    }
    
    private static int GetInt(SQLiteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? 0 : reader.GetInt32(ordinal);
    }
    
    /// <summary>
    /// Get synced sessions that have unsynced lap times (orphaned lap times from auto-sync during session)
    /// </summary>
    public List<(int LocalId, int ServerId, string Track)> GetSessionsWithUnsyncedLapTimes()
    {
        var sessions = new List<(int LocalId, int ServerId, string Track)>();
        if (_connection == null) return sessions;

        // The cheap lap_times test first: in the order below SQLite only looks at the telemetry of a session that has a lap to
        // send. The other way round it read all 2.5 million telemetry rows on every sync, on the UI thread: a 3.7 s freeze of
        // the coaches every five minutes and 26 s at an ACC race start (26 October 2026; now 1 ms).
        var sql = @"SELECT s.id, s.server_id, s.track FROM sessions s
                    WHERE s.server_id IS NOT NULL AND s.synced = 1
                    AND EXISTS (SELECT 1 FROM lap_times lt WHERE lt.session_id = s.id AND lt.synced = 0)
                    AND NOT EXISTS (SELECT 1 FROM pending_telemetry_batches b WHERE b.session_id = s.id)
                    AND NOT EXISTS (SELECT 1 FROM telemetry t WHERE t.session_id = s.id AND t.synced = 0)";
        using var cmd = new SQLiteCommand(sql, _connection);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            sessions.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)));
        }
        return sessions;
    }

    public List<SyncLapTime> GetUnsyncedLapTimes(int sessionId)
    {
        var laps = new List<SyncLapTime>();
        if (_connection == null) return laps;
        
        var sql = @"SELECT id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp
                    FROM lap_times WHERE session_id = @session AND synced = 0";
        
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@session", sessionId);
        using var reader = cmd.ExecuteReader();
        
        while (reader.Read())
        {
            laps.Add(new SyncLapTime
            {
                LocalId = reader.GetInt32(0),
                LapNumber = reader.GetInt32(1),
                LapTime = reader.GetFloat(2),
                Sector1 = reader.IsDBNull(3) ? null : reader.GetFloat(3),
                Sector2 = reader.IsDBNull(4) ? null : reader.GetFloat(4),
                Sector3 = reader.IsDBNull(5) ? null : reader.GetFloat(5),
                Valid = reader.GetInt32(6) == 1,
                Timestamp = reader.GetString(7)
            });
        }
        return laps;
    }
    
    public void MarkSessionSynced(int localSessionId, int serverId)
    {
        if (_connection == null) return;

        // Only mark the session row itself — telemetry and lap_times are marked
        // individually as they are confirmed uploaded by MarkTelemetrySynced/MarkLapTimeSynced
        var sql = "UPDATE sessions SET synced = 1, server_id = @serverId, upload_completion_pending = 1 WHERE id = @id";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@serverId", serverId);
        cmd.Parameters.AddWithValue("@id", localSessionId);
        cmd.ExecuteNonQuery();
    }

    public void StoreServerSessionId(int localSessionId, int serverId)
    {
        if (_connection == null) return;

        // Store server_id WITHOUT marking as synced — allows resume of telemetry upload
        var sql = "UPDATE sessions SET server_id = @serverId, upload_completion_pending = 1 WHERE id = @id";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@serverId", serverId);
        cmd.Parameters.AddWithValue("@id", localSessionId);
        cmd.ExecuteNonQuery();
    }
    
    public void MarkTelemetrySynced(List<int> localIds)
    {
        if (_connection == null || localIds.Count == 0) return;

        var sql = $"UPDATE telemetry SET synced = 1 WHERE id IN ({string.Join(",", localIds)})";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.ExecuteNonQuery();
    }

    public void MarkLapTimesSynced(List<int> localIds)
    {
        if (_connection == null || localIds.Count == 0) return;
        using var transaction = _connection.BeginTransaction();
        using (var pending = new SQLiteCommand("UPDATE sessions SET upload_completion_pending = 1 WHERE id IN "
            + $"(SELECT session_id FROM lap_times WHERE id IN ({string.Join(",", localIds)}))", _connection))
            pending.ExecuteNonQuery();
        var sql = $"UPDATE lap_times SET synced = 1 WHERE id IN ({string.Join(",", localIds)})";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.ExecuteNonQuery();
        transaction.Commit();
    }

    // ── Corner passes to the server ──────────────────────────────────────────
    // Saved by the corner detection since March, never sent (found 17 October 2026): the server's corner benchmarks and the
    // per-corner summary of its analysis read them. They go after the session itself, so only sessions on the server.

    /// <summary>Sessions on the server (fully synced) that still have corner passes to send, the one recording now left out.</summary>
    public List<(int LocalId, int ServerId, string Track)> GetSessionsWithUnsyncedCornerPasses()
    {
        var sessions = new List<(int LocalId, int ServerId, string Track)>();
        if (_connection == null) return sessions;

        var sql = @"SELECT s.id, s.server_id, s.track FROM sessions s
                    WHERE s.server_id IS NOT NULL AND s.synced = 1 AND s.id <> @current
                    AND EXISTS (SELECT 1 FROM corner_passes cp WHERE cp.session_id = s.id AND cp.synced = 0)
                    ORDER BY s.id";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@current", _currentSessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            sessions.Add((reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? "" : reader.GetString(2)));
        return sessions;
    }

    /// <summary>The next corner passes of a session not sent yet, in the order they were driven.</summary>
    public List<(int LocalId, CornerPassData Pass)> GetUnsyncedCornerPasses(int sessionId, int max)
    {
        var passes = new List<(int, CornerPassData)>();
        if (_connection == null) return passes;

        var sql = @"SELECT id, lap_number, corner_number, IFNULL(entry_time, 0), IFNULL(apex_time, 0), IFNULL(exit_time, 0),
                    IFNULL(brake_point_distance, 0), IFNULL(max_brake_pressure, 0), IFNULL(entry_speed, 0), IFNULL(apex_speed, 0),
                    IFNULL(exit_speed, 0), IFNULL(min_speed, 0), IFNULL(trail_braking, 0), IFNULL(throttle_on_apex, 0),
                    IFNULL(max_steering, 0), IFNULL(entry_gear, 0), IFNULL(apex_gear, 0), IFNULL(exit_gear, 0)
                    FROM corner_passes WHERE session_id = @session AND synced = 0
                    ORDER BY id LIMIT @max";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@session", sessionId);
        cmd.Parameters.AddWithValue("@max", max);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            passes.Add((r.GetInt32(0), new CornerPassData
            {
                SessionId = sessionId,
                LapNumber = r.GetInt32(1),
                CornerNumber = r.GetInt32(2),
                EntryTime = r.GetFloat(3),
                ApexTime = r.GetFloat(4),
                ExitTime = r.GetFloat(5),
                BrakePointDistance = r.GetFloat(6),
                MaxBrakePressure = r.GetFloat(7),
                EntrySpeed = r.GetFloat(8),
                ApexSpeed = r.GetFloat(9),
                ExitSpeed = r.GetFloat(10),
                MinSpeed = r.GetFloat(11),
                TrailBraking = r.GetInt32(12) == 1,
                ThrottleOnApex = r.GetFloat(13),
                MaxSteering = r.GetFloat(14),
                EntryGear = r.GetInt32(15),
                ApexGear = r.GetInt32(16),
                ExitGear = r.GetInt32(17),
            }));
        }
        return passes;
    }

    /// <summary>Every pass of a session marked sent (the server refused the session).</summary>
    public void MarkAllCornerPassesSynced(int sessionId)
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand("UPDATE corner_passes SET synced = 1 WHERE session_id = @session", _connection);
        cmd.Parameters.AddWithValue("@session", sessionId);
        cmd.ExecuteNonQuery();
    }

    public void MarkCornerPassesSynced(List<int> localIds)
    {
        if (_connection == null || localIds.Count == 0) return;

        var sql = $"UPDATE corner_passes SET synced = 1 WHERE id IN ({string.Join(",", localIds)})";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.ExecuteNonQuery();
    }

    public void ResetSyncStatus()
    {
        if (_connection == null) return;

        using var transaction = _connection.BeginTransaction();

        using (var cmd = new SQLiteCommand("UPDATE sessions SET synced = 0, server_id = NULL, upload_completion_pending = 0", _connection))
            cmd.ExecuteNonQuery();

        using (var cmd = new SQLiteCommand("DELETE FROM pending_telemetry_batches", _connection))
            cmd.ExecuteNonQuery();

        using (var cmd = new SQLiteCommand("UPDATE telemetry SET synced = 0", _connection))
            cmd.ExecuteNonQuery();

        using (var cmd = new SQLiteCommand("UPDATE lap_times SET synced = 0", _connection))
            cmd.ExecuteNonQuery();

        transaction.Commit();
        System.Diagnostics.Debug.WriteLine("[LocalStore] Sync status reset for all records");
    }
    
    /// <summary>
    /// Get all server_ids that already exist locally (for pull-sync dedup)
    /// </summary>
    public HashSet<int> GetAllServerSessionIds()
    {
        var ids = new HashSet<int>();
        if (_connection == null) return ids;

        using var cmd = new SQLiteCommand("SELECT server_id FROM sessions WHERE server_id IS NOT NULL AND server_id > 0", _connection);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetInt32(0));
        }
        return ids;
    }

    /// <summary>
    /// Insert a session pulled from the server (already synced, has server_id)
    /// </summary>
    public int InsertPulledSession(JsonElement session)
    {
        if (_connection == null) return 0;

        var sql = @"INSERT INTO sessions (track, track_variation, car, car_class, session_type, track_length,
                        started_at, ended_at, game_name,
                        weather_ambient_temp, weather_track_temp, weather_rain_density, weather_wind_speed,
                        setup_brake_bias, setup_wing_front, setup_wing_rear, setup_fuel_capacity, setup_fuel_start,
                        setup_anti_lock, setup_traction_control,
                        setup_tyre_pressure_fl, setup_tyre_pressure_fr, setup_tyre_pressure_rl, setup_tyre_pressure_rr,
                        setup_ride_height_fl, setup_ride_height_fr, setup_ride_height_rl, setup_ride_height_rr,
                        setup_ers_mode, setup_max_rpm, setup_num_gears,
                        synced, server_id, pull_completed, pull_offset, client_session_id, sync_origin)
                    VALUES (@track, @trackVar, @car, @carClass, @type, @trackLen,
                        @startedAt, @endedAt, @gameName,
                        @ambTemp, @trackTmp, @rain, @wind,
                        @bb, @wf, @wr, @fc, @fs, @al, @tc,
                        @tpfl, @tpfr, @tprl, @tprr,
                        @rhfl, @rhfr, @rhrl, @rhrr,
                        @ers, @rpm, @gears,
                        1, @serverId, 0, 0, @clientSessionId, 'server')";

        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@track", GetJsonString(session, "track_name"));
        cmd.Parameters.AddWithValue("@trackVar", GetJsonStringOrNull(session, "track_variation"));
        cmd.Parameters.AddWithValue("@car", GetJsonString(session, "car_name"));
        cmd.Parameters.AddWithValue("@carClass", GetJsonStringOrNull(session, "car_class"));
        cmd.Parameters.AddWithValue("@type", GetJsonString(session, "session_type"));
        cmd.Parameters.AddWithValue("@trackLen", GetJsonFloat(session, "track_length"));
        cmd.Parameters.AddWithValue("@startedAt", GetJsonString(session, "started_at"));
        cmd.Parameters.AddWithValue("@endedAt", GetJsonStringOrNull(session, "ended_at"));
        cmd.Parameters.AddWithValue("@gameName", GetJsonStringOrNull(session, "game_name"));
        cmd.Parameters.AddWithValue("@ambTemp", GetJsonFloatOrNull(session, "weather_ambient_temp"));
        cmd.Parameters.AddWithValue("@trackTmp", GetJsonFloatOrNull(session, "weather_track_temp"));
        cmd.Parameters.AddWithValue("@rain", GetJsonFloatOrNull(session, "weather_rain_density"));
        cmd.Parameters.AddWithValue("@wind", GetJsonFloatOrNull(session, "weather_wind_speed"));
        cmd.Parameters.AddWithValue("@bb", GetJsonFloat(session, "setup_brake_bias"));
        cmd.Parameters.AddWithValue("@wf", GetJsonFloat(session, "setup_wing_front"));
        cmd.Parameters.AddWithValue("@wr", GetJsonFloat(session, "setup_wing_rear"));
        cmd.Parameters.AddWithValue("@fc", GetJsonFloat(session, "setup_fuel_capacity"));
        cmd.Parameters.AddWithValue("@fs", GetJsonFloat(session, "setup_fuel_start"));
        cmd.Parameters.AddWithValue("@al", GetJsonInt(session, "setup_anti_lock"));
        cmd.Parameters.AddWithValue("@tc", GetJsonInt(session, "setup_traction_control"));
        cmd.Parameters.AddWithValue("@tpfl", GetJsonFloat(session, "setup_tyre_pressure_fl"));
        cmd.Parameters.AddWithValue("@tpfr", GetJsonFloat(session, "setup_tyre_pressure_fr"));
        cmd.Parameters.AddWithValue("@tprl", GetJsonFloat(session, "setup_tyre_pressure_rl"));
        cmd.Parameters.AddWithValue("@tprr", GetJsonFloat(session, "setup_tyre_pressure_rr"));
        cmd.Parameters.AddWithValue("@rhfl", GetJsonFloat(session, "setup_ride_height_fl"));
        cmd.Parameters.AddWithValue("@rhfr", GetJsonFloat(session, "setup_ride_height_fr"));
        cmd.Parameters.AddWithValue("@rhrl", GetJsonFloat(session, "setup_ride_height_rl"));
        cmd.Parameters.AddWithValue("@rhrr", GetJsonFloat(session, "setup_ride_height_rr"));
        cmd.Parameters.AddWithValue("@ers", GetJsonInt(session, "setup_ers_mode"));
        cmd.Parameters.AddWithValue("@rpm", GetJsonFloat(session, "setup_max_rpm"));
        cmd.Parameters.AddWithValue("@gears", GetJsonInt(session, "setup_num_gears"));
        cmd.Parameters.AddWithValue("@serverId", GetJsonInt(session, "id"));
        cmd.Parameters.AddWithValue("@clientSessionId", GetJsonStringOrNull(session, "client_session_id"));
        cmd.ExecuteNonQuery();

        return (int)_connection.LastInsertRowId;
    }

    /// <summary>
    /// Insert a batch of telemetry records pulled from the server
    /// Uses a transaction for performance
    /// </summary>
    public void InsertPulledTelemetry(int localSessionId, JsonElement telemetryArray, int? expectedOffset = null, long? nextAfterId = null)
    {
        if (_connection == null || telemetryArray.ValueKind != JsonValueKind.Array) return;

        if (expectedOffset.HasValue && GetPullOffset(localSessionId) != expectedOffset.Value)
            throw new InvalidOperationException("The download offset changed; reload its progress before retrying.");
        using var transaction = _connection.BeginTransaction();
        try
        {
            foreach (var record in telemetryArray.EnumerateArray())
            {
                var sql = @"INSERT INTO telemetry
                    (session_id, timestamp, lap, lap_distance, current_sector, lap_invalidated, position,
                     lap_time, sector1_time, sector2_time, sector3_time,
                     throttle, brake, steering, clutch, handbrake,
                     speed, rpm, gear, boost_amount, engine_torque, turbo_boost, brake_bias,
                     fuel_level,
                     local_accel_x, local_accel_y, local_accel_z,
                     orientation_x, orientation_y, orientation_z,
                     world_pos_x, world_pos_y, world_pos_z,
                     tyre_temp_fl, tyre_temp_fr, tyre_temp_rl, tyre_temp_rr,
                     tyre_wear_fl, tyre_wear_fr, tyre_wear_rl, tyre_wear_rr,
                     tyre_pressure_fl, tyre_pressure_fr, tyre_pressure_rl, tyre_pressure_rr,
                     brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr,
                     oil_temp, water_temp, ambient_temp, track_temp,
                     aero_damage, engine_damage, crash_state,
                     pit_mode, flag_colour,
                     rain_density, wind_speed, wing_front, wing_rear,
                     synced)
                    VALUES
                    (@session, @time, @lap, @dist, @sector, @invalid, @pos,
                     @laptime, @s1, @s2, @s3,
                     @throttle, @brake, @steering, @clutch, @handbrake,
                     @speed, @rpm, @gear, @boost, @torque, @turbo, @brakeBias,
                     @fuel,
                     @lax, @lay, @laz,
                     @ox, @oy, @oz,
                     @wpx, @wpy, @wpz,
                     @ttfl, @ttfr, @ttrl, @ttrr,
                     @twfl, @twfr, @twrl, @twrr,
                     @tpfl, @tpfr, @tprl, @tprr,
                     @btfl, @btfr, @btrl, @btrr,
                     @oilT, @waterT, @ambT, @trackT,
                     @aeroDmg, @engDmg, @crash,
                     @pitMode, @flag,
                     @rain, @wind, @wf, @wr,
                     1)";

                using var cmd = new SQLiteCommand(sql, _connection);
                cmd.Parameters.AddWithValue("@session", localSessionId);
                cmd.Parameters.AddWithValue("@time", GetJsonString(record, "timestamp"));
                cmd.Parameters.AddWithValue("@lap", GetJsonInt(record, "lap"));
                cmd.Parameters.AddWithValue("@dist", GetJsonFloat(record, "lap_distance"));
                cmd.Parameters.AddWithValue("@sector", GetJsonInt(record, "current_sector"));
                cmd.Parameters.AddWithValue("@invalid", GetJsonInt(record, "lap_invalidated"));
                cmd.Parameters.AddWithValue("@pos", GetJsonInt(record, "position"));
                cmd.Parameters.AddWithValue("@laptime", GetJsonFloat(record, "lap_time"));
                cmd.Parameters.AddWithValue("@s1", GetJsonFloat(record, "sector1_time"));
                cmd.Parameters.AddWithValue("@s2", GetJsonFloat(record, "sector2_time"));
                cmd.Parameters.AddWithValue("@s3", GetJsonFloat(record, "sector3_time"));
                cmd.Parameters.AddWithValue("@throttle", GetJsonFloat(record, "throttle"));
                cmd.Parameters.AddWithValue("@brake", GetJsonFloat(record, "brake"));
                cmd.Parameters.AddWithValue("@steering", GetJsonFloat(record, "steering"));
                cmd.Parameters.AddWithValue("@clutch", GetJsonFloat(record, "clutch"));
                cmd.Parameters.AddWithValue("@handbrake", GetJsonFloat(record, "handbrake"));
                cmd.Parameters.AddWithValue("@speed", GetJsonFloat(record, "speed"));
                cmd.Parameters.AddWithValue("@rpm", GetJsonFloat(record, "rpm"));
                cmd.Parameters.AddWithValue("@gear", GetJsonInt(record, "gear"));
                cmd.Parameters.AddWithValue("@boost", GetJsonFloat(record, "boost_amount"));
                cmd.Parameters.AddWithValue("@torque", GetJsonFloat(record, "engine_torque"));
                cmd.Parameters.AddWithValue("@turbo", GetJsonFloat(record, "turbo_boost"));
                cmd.Parameters.AddWithValue("@brakeBias", GetJsonFloat(record, "brake_bias"));
                cmd.Parameters.AddWithValue("@fuel", GetJsonFloat(record, "fuel_level"));
                cmd.Parameters.AddWithValue("@lax", GetJsonFloat(record, "local_accel_x"));
                cmd.Parameters.AddWithValue("@lay", GetJsonFloat(record, "local_accel_y"));
                cmd.Parameters.AddWithValue("@laz", GetJsonFloat(record, "local_accel_z"));
                cmd.Parameters.AddWithValue("@ox", GetJsonFloat(record, "orientation_x"));
                cmd.Parameters.AddWithValue("@oy", GetJsonFloat(record, "orientation_y"));
                cmd.Parameters.AddWithValue("@oz", GetJsonFloat(record, "orientation_z"));
                cmd.Parameters.AddWithValue("@wpx", GetJsonFloat(record, "world_pos_x"));
                cmd.Parameters.AddWithValue("@wpy", GetJsonFloat(record, "world_pos_y"));
                cmd.Parameters.AddWithValue("@wpz", GetJsonFloat(record, "world_pos_z"));
                cmd.Parameters.AddWithValue("@ttfl", GetJsonFloat(record, "tyre_temp_fl"));
                cmd.Parameters.AddWithValue("@ttfr", GetJsonFloat(record, "tyre_temp_fr"));
                cmd.Parameters.AddWithValue("@ttrl", GetJsonFloat(record, "tyre_temp_rl"));
                cmd.Parameters.AddWithValue("@ttrr", GetJsonFloat(record, "tyre_temp_rr"));
                cmd.Parameters.AddWithValue("@twfl", GetJsonFloat(record, "tyre_wear_fl"));
                cmd.Parameters.AddWithValue("@twfr", GetJsonFloat(record, "tyre_wear_fr"));
                cmd.Parameters.AddWithValue("@twrl", GetJsonFloat(record, "tyre_wear_rl"));
                cmd.Parameters.AddWithValue("@twrr", GetJsonFloat(record, "tyre_wear_rr"));
                cmd.Parameters.AddWithValue("@tpfl", GetJsonFloat(record, "tyre_pressure_fl"));
                cmd.Parameters.AddWithValue("@tpfr", GetJsonFloat(record, "tyre_pressure_fr"));
                cmd.Parameters.AddWithValue("@tprl", GetJsonFloat(record, "tyre_pressure_rl"));
                cmd.Parameters.AddWithValue("@tprr", GetJsonFloat(record, "tyre_pressure_rr"));
                cmd.Parameters.AddWithValue("@btfl", GetJsonFloat(record, "brake_temp_fl"));
                cmd.Parameters.AddWithValue("@btfr", GetJsonFloat(record, "brake_temp_fr"));
                cmd.Parameters.AddWithValue("@btrl", GetJsonFloat(record, "brake_temp_rl"));
                cmd.Parameters.AddWithValue("@btrr", GetJsonFloat(record, "brake_temp_rr"));
                cmd.Parameters.AddWithValue("@oilT", GetJsonFloat(record, "oil_temp"));
                cmd.Parameters.AddWithValue("@waterT", GetJsonFloat(record, "water_temp"));
                cmd.Parameters.AddWithValue("@ambT", GetJsonFloat(record, "ambient_temp"));
                cmd.Parameters.AddWithValue("@trackT", GetJsonFloat(record, "track_temp"));
                cmd.Parameters.AddWithValue("@aeroDmg", GetJsonFloat(record, "aero_damage"));
                cmd.Parameters.AddWithValue("@engDmg", GetJsonFloat(record, "engine_damage"));
                cmd.Parameters.AddWithValue("@crash", GetJsonInt(record, "crash_state"));
                cmd.Parameters.AddWithValue("@pitMode", GetJsonInt(record, "pit_mode"));
                cmd.Parameters.AddWithValue("@flag", GetJsonInt(record, "flag_colour"));
                cmd.Parameters.AddWithValue("@rain", GetJsonFloat(record, "rain_density"));
                cmd.Parameters.AddWithValue("@wind", GetJsonFloat(record, "wind_speed"));
                cmd.Parameters.AddWithValue("@wf", GetJsonFloat(record, "wing_front"));
                cmd.Parameters.AddWithValue("@wr", GetJsonFloat(record, "wing_rear"));
                cmd.ExecuteNonQuery();
            }
            if (expectedOffset.HasValue)
            {
                using var progress = new SQLiteCommand("UPDATE sessions SET pull_offset = @offset, pull_after_id = @after WHERE id = @id", _connection);
                progress.Parameters.AddWithValue("@offset", expectedOffset.Value + telemetryArray.GetArrayLength());
                progress.Parameters.AddWithValue("@id", localSessionId);
                progress.Parameters.AddWithValue("@after", (object?)nextAfterId ?? DBNull.Value);
                progress.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <summary>
    /// Insert lap times pulled from the server
    /// </summary>
    public void InsertPulledLapTimes(int localSessionId, JsonElement lapsArray, bool completePull = false, bool replaceExisting = false)
    {
        if (_connection == null || lapsArray.ValueKind != JsonValueKind.Array) return;

        using var transaction = _connection.BeginTransaction();
        try
        {
            if (completePull || replaceExisting)
            {
                using var clear = new SQLiteCommand("DELETE FROM lap_times WHERE session_id = @id AND synced = 1", _connection);
                clear.Parameters.AddWithValue("@id", localSessionId);
                clear.ExecuteNonQuery();
            }
            foreach (var lap in lapsArray.EnumerateArray())
            {
                var sql = @"INSERT INTO lap_times (session_id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp, synced)
                            VALUES (@session, @lapNum, @lapTime, @s1, @s2, @s3, @valid, @ts, 1)";
                using var cmd = new SQLiteCommand(sql, _connection);
                cmd.Parameters.AddWithValue("@session", localSessionId);
                cmd.Parameters.AddWithValue("@lapNum", GetJsonInt(lap, "lap_number"));
                cmd.Parameters.AddWithValue("@lapTime", GetJsonFloat(lap, "lap_time"));
                cmd.Parameters.AddWithValue("@s1", GetJsonFloatOrNull(lap, "sector1"));
                cmd.Parameters.AddWithValue("@s2", GetJsonFloatOrNull(lap, "sector2"));
                cmd.Parameters.AddWithValue("@s3", GetJsonFloatOrNull(lap, "sector3"));
                cmd.Parameters.AddWithValue("@valid", GetJsonInt(lap, "valid"));
                cmd.Parameters.AddWithValue("@ts", GetJsonString(lap, "timestamp"));
                cmd.ExecuteNonQuery();
            }
            if (completePull)
            {
                using var done = new SQLiteCommand("UPDATE sessions SET pull_completed = 1 WHERE id = @id", _connection);
                done.Parameters.AddWithValue("@id", localSessionId);
                done.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // JSON helper methods for pull-sync
    private string GetJsonString(JsonElement el, string prop)
    {
        return el.TryGetProperty(prop, out var val) && val.ValueKind != JsonValueKind.Null
            ? val.ToString() : "";
    }

    private object GetJsonStringOrNull(JsonElement el, string prop)
    {
        return el.TryGetProperty(prop, out var val) && val.ValueKind != JsonValueKind.Null
            ? val.ToString() : DBNull.Value;
    }

    private float GetJsonFloat(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number)
            return val.GetSingle();
        return 0f;
    }

    private object GetJsonFloatOrNull(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number)
            return val.GetSingle();
        return DBNull.Value;
    }

    private int GetJsonInt(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var val))
        {
            if (val.ValueKind == JsonValueKind.Number) return val.GetInt32();
            if (val.ValueKind == JsonValueKind.True) return 1;
        }
        return 0;
    }

    #endregion

    #region Statistics
    
    /// <summary>Whether anything was ever driven with PitCrew on this profile (the first-ride card is for those who did not).</summary>
    public bool HasAnySession()
    {
        if (_connection == null) return false;
        using var cmd = new SQLiteCommand("SELECT EXISTS(SELECT 1 FROM sessions)", _connection);
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }

    public int GetUnsyncedSessionCount()
    {
        if (_connection == null) return 0;
        using var cmd = new SQLiteCommand("SELECT COUNT(*) FROM sessions WHERE synced = 0 AND server_id IS NULL", _connection);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    
    public int GetUnsyncedTelemetryCount()
    {
        if (_connection == null) return 0;
        using var cmd = new SQLiteCommand("SELECT COUNT(*) FROM telemetry WHERE synced = 0", _connection);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    
    public int GetUnsyncedLapTimeCount()
    {
        if (_connection == null) return 0;
        using var cmd = new SQLiteCommand("SELECT COUNT(*) FROM lap_times WHERE synced = 0", _connection);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public SyncStats GetSyncStats()
    {
        return new SyncStats
        {
            UnsyncedSessions = GetUnsyncedSessionCount() + GetPartialSyncedSessions().Count,
            UnsyncedTelemetry = GetUnsyncedTelemetryCount(),
            UnsyncedLapTimes = GetUnsyncedLapTimeCount()
        };
    }

    private void UpdateRecordCount()
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand("SELECT COUNT(*) FROM telemetry", _connection);
        TotalRecords = Convert.ToInt32(cmd.ExecuteScalar());
    }

    public string GetDatabasePath() => _dbPath;

    /// <summary>
    /// A new read-only connection to the database, for queries next to the writer (the benchmarks, the ratings, Jack's and
    /// Carlo's history). The caller opens and disposes it.
    /// </summary>
    public System.Data.Common.DbConnection CreateReadConnection()
    {
        if (string.IsNullOrEmpty(_dbPath))
            throw new InvalidOperationException("Database not initialized. Call Initialize() first.");
        return LocalTelemetryDatabase.CreateConnection(_dbPath, readOnly: true);
    }

    /// <summary>
    /// A store that only reads an existing database, for a tool or a process next to the app (the AI coach tools' test,
    /// later the MCP server): no writer and no migrations, so nothing in the file changes. Only what reads through
    /// <see cref="CreateReadConnection"/> works; <see cref="IsInitialized"/> stays false.
    /// </summary>
    public static LocalTelemetryStore OpenForReading(string dbPath)
    {
        if (!File.Exists(dbPath)) throw new FileNotFoundException("no PitCrew database here", dbPath);
        return new LocalTelemetryStore { _dbPath = dbPath };
    }
    
    public long GetDatabaseSize()
    {
        if (string.IsNullOrEmpty(_dbPath) || !File.Exists(_dbPath)) return 0;
        return new FileInfo(_dbPath).Length;
    }

    /// <summary>
    /// Get all sessions (for summarizer/AI context)
    /// </summary>
    public List<SessionInfo> GetAllSessions()
    {
        var sessions = new List<SessionInfo>();
        if (_connection == null) return sessions;
        
        var sql = "SELECT s.id, s.track, s.car, s.session_type, s.started_at, s.ended_at, s.synced, s.track_variation, "
            + "(SELECT COUNT(*) FROM telemetry t WHERE t.session_id=s.id), s.game_name FROM sessions s ORDER BY s.started_at DESC";
        using var cmd = new SQLiteCommand(sql, _connection);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            sessions.Add(new SessionInfo
            {
                Id = reader.GetInt32(0),
                Track = reader.GetString(1),
                Car = reader.GetString(2),
                SessionType = reader.GetString(3),
                StartedAt = DateTime.TryParse(reader.GetString(4), out var dt) ? dt : DateTime.MinValue,
                EndedAt = reader.IsDBNull(5) ? null : (DateTime.TryParse(reader.GetString(5), out var dt2) ? dt2 : null),
                Synced = reader.GetInt32(6) == 1,
                TrackVariation = reader.IsDBNull(7) ? "" : reader.GetString(7),
                RecordCount = reader.GetInt32(8),
                Game = reader.IsDBNull(9) ? "" : reader.GetString(9)
            });
        }
        return sessions;
    }

    /// <summary>
    /// Get lap times for a session (for summarizer)
    /// </summary>
    public List<SyncLapTime> GetLapTimesForSession(int sessionId)
    {
        var laps = new List<SyncLapTime>();
        if (_connection == null) return laps;
        var sql = "SELECT id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp FROM lap_times WHERE session_id = @session ORDER BY lap_number";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@session", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            laps.Add(new SyncLapTime
            {
                LocalId = reader.GetInt32(0),
                LapNumber = reader.GetInt32(1),
                LapTime = reader.GetFloat(2),
                Sector1 = reader.IsDBNull(3) ? null : reader.GetFloat(3),
                Sector2 = reader.IsDBNull(4) ? null : reader.GetFloat(4),
                Sector3 = reader.IsDBNull(5) ? null : reader.GetFloat(5),
                Valid = reader.GetInt32(6) == 1,
                Timestamp = reader.GetString(7)
            });
        }
        return laps;
    }

    /// <summary>
    /// Het nummer dat deze sessie op de server heeft, of 0 als hij daar nog
    /// niet staat.
    ///
    /// Het kampioenschap stuurt dit mee met een uitslag, zodat de rondetijden
    /// van die race later terug te vinden zijn. Is de sessie nog niet
    /// gesynchroniseerd, dan is 0 het eerlijke antwoord - de server zoekt dan
    /// zelf op circuitnaam.
    /// </summary>
    public int GetServerSessionId(int localSessionId)
    {
        if (_connection == null) return 0;

        var sql = "SELECT server_id FROM sessions WHERE id = @id";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@id", localSessionId);
        var value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);
    }

    /// <summary>
    /// Get lap count for a session identified by server_id (for dashboard display fallback)
    /// </summary>
    /// <summary>The local session that was uploaded as this server session; 0 when there is none on this PC.</summary>
    public int GetLocalSessionIdByServerId(int serverId)
    {
        if (_connection == null || serverId <= 0) return 0;
        using var cmd = new SQLiteCommand("SELECT id FROM sessions WHERE server_id = @sid ORDER BY id DESC LIMIT 1", _connection);
        cmd.Parameters.AddWithValue("@sid", serverId);
        return cmd.ExecuteScalar() is long id ? (int)id : 0;
    }

    public int GetLapCountByServerId(int serverId)
    {
        if (_connection == null) return 0;

        var sql = @"SELECT COUNT(*) FROM lap_times lt
                    JOIN sessions s ON s.id = lt.session_id
                    WHERE s.server_id = @sid";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@sid", serverId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Get the all-time best valid lap time for a specific track+car combination
    /// </summary>
    public float? GetAllTimeBestLap(string track, string car)
    {
        if (_connection == null || string.IsNullOrEmpty(track) || string.IsNullOrEmpty(car)) return null;
        var sql = @"SELECT MIN(lt.lap_time) FROM lap_times lt
                    JOIN sessions s ON lt.session_id = s.id
                    WHERE s.track = @track AND s.car = @car AND lt.valid = 1 AND lt.lap_time > 0";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@track", track);
        cmd.Parameters.AddWithValue("@car", car);
        var result = cmd.ExecuteScalar();
        if (result != null && result != DBNull.Value)
            return Convert.ToSingle(result);
        return null;
    }

    /// <summary>
    /// Your fastest saved valid lap with this car on this track (in this game, on a layout of this length) as a trace for the delta:
    /// the "personal best" mode. A lap whose frames do not make a whole, regular lap (frames missing, the pit lane, a recording from
    /// before laps were checked) is passed over for the next fastest. Null when there is none. Reads on its own connection: call
    /// it off the UI thread.
    /// </summary>
    public PitCrewSharp.Core.Timing.LapTrace? GetPersonalBestTrace(string game, string track, string car, float trackLength)
    {
        if (string.IsNullOrEmpty(track) || string.IsNullOrEmpty(car)) return null;
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            var candidates = new List<(long Session, int Lap, double Time, double Length)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT lt.session_id, lt.lap_number, lt.lap_time, COALESCE(s.track_length, 0)
                    FROM lap_times lt JOIN sessions s ON lt.session_id = s.id
                    WHERE s.track = @track AND s.car = @car AND lt.valid = 1 AND lt.lap_time > 0
                      AND (@game = '' OR COALESCE(s.game_name, '') = '' OR s.game_name = @game)
                    ORDER BY lt.lap_time ASC LIMIT 8";
                cmd.Parameters.AddWithValue("@track", track);
                cmd.Parameters.AddWithValue("@car", car);
                cmd.Parameters.AddWithValue("@game", game ?? "");
                using var r = cmd.ExecuteReader();
                while (r.Read()) candidates.Add((r.GetInt64(0), r.GetInt32(1), r.GetDouble(2), r.GetDouble(3)));
            }
            foreach (var (session, lapNumber, lapTime, length) in candidates)
            {
                // Another layout under the same name (a National and a GP circuit) is no reference.
                if (trackLength > 0 && length > 0 && Math.Abs(length - trackLength) > trackLength * 0.02) continue;
                int telemetryLap = ResolveTelemetryLap(conn, session, lapNumber, lapTime);
                var frames = new List<(float, float)>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT lap_distance, lap_time FROM telemetry
                        WHERE session_id = @sid AND lap = @lap AND lap_distance IS NOT NULL AND lap_time IS NOT NULL
                        ORDER BY timestamp, id";
                    cmd.Parameters.AddWithValue("@sid", session);
                    cmd.Parameters.AddWithValue("@lap", telemetryLap);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) frames.Add((r.GetFloat(0), r.GetFloat(1)));
                }
                float length0 = trackLength > 0 ? trackLength : (float)length;
                // Assetto Corsa sessions recorded before 28 September 2026 hold the place on the track's spline (0..1), not metres.
                if (length0 > 100 && frames.Count > 0 && frames.Max(f => f.Item1) <= 1.01f)
                    frames = frames.Select(f => (f.Item1 * length0, f.Item2)).ToList();
                var trace = PitCrewSharp.Core.Timing.LapTrace.FromFrames(frames, length0, (float)lapTime);
                if (trace is { Irregular: false, FlyingStart: true } && (length0 <= 0 || trace.EndDistance - trace.StartDistance >= length0 * 0.9f))
                    return trace;
                System.Diagnostics.Debug.WriteLine($"[LocalStore] Personal best {session}:{lapNumber} ({lapTime:F3}) has no usable trace, trying the next");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetPersonalBestTrace error: {ex.Message}");
        }
        return null;
    }

    
    #endregion

    #region Corner & Track Layout Methods
    
    public TrackLayout? LoadTrackLayout(string trackName, string trackVariation)
    {
        if (_connection == null) return null;
        
        var sql = "SELECT track_name, track_variation, track_length, corners_json, laps_analyzed, game_version, last_updated FROM track_layouts WHERE track_name = @name AND (track_variation = @var OR (@var IS NULL AND track_variation IS NULL))";
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@name", trackName);
        cmd.Parameters.AddWithValue("@var", string.IsNullOrEmpty(trackVariation) ? DBNull.Value : trackVariation);
        using var reader = cmd.ExecuteReader();
        
        if (reader.Read())
        {
            var layout = new TrackLayout
            {
                TrackName = reader.GetString(0),
                TrackVariation = reader.IsDBNull(1) ? "" : reader.GetString(1),
                TrackLength = reader.GetFloat(2),
                LapsAnalyzed = reader.GetInt32(4),
                GameVersion = reader.IsDBNull(5) ? "" : reader.GetString(5),
                LastUpdated = DateTime.Parse(reader.GetString(6))
            };
            
            var cornersJson = reader.IsDBNull(3) ? "[]" : reader.GetString(3);
            layout.Corners = JsonSerializer.Deserialize<List<Corner>>(cornersJson) ?? new();
            return layout;
        }
        return null;
    }
    
    public void SaveTrackLayout(TrackLayout layout)
    {
        if (_connection == null) return;
        
        var cornersJson = JsonSerializer.Serialize(layout.Corners);
        var sql = @"INSERT OR REPLACE INTO track_layouts 
            (track_name, track_variation, track_length, corners_json, laps_analyzed, game_version, last_updated)
            VALUES (@name, @var, @length, @corners, @laps, @version, @updated)";
        
        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@name", layout.TrackName);
        cmd.Parameters.AddWithValue("@var", string.IsNullOrEmpty(layout.TrackVariation) ? DBNull.Value : layout.TrackVariation);
        cmd.Parameters.AddWithValue("@length", layout.TrackLength);
        cmd.Parameters.AddWithValue("@corners", cornersJson);
        cmd.Parameters.AddWithValue("@laps", layout.LapsAnalyzed);
        cmd.Parameters.AddWithValue("@version", layout.GameVersion);
        cmd.Parameters.AddWithValue("@updated", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }
    
    public void SaveCornerPass(CornerPassData pass)
    {
        if (_connection == null || _currentSessionId == 0) return;

        var sql = @"INSERT INTO corner_passes
            (session_id, lap_number, corner_number, entry_time, apex_time, exit_time,
             brake_point_distance, max_brake_pressure, entry_speed, apex_speed, exit_speed, min_speed,
             trail_braking, throttle_on_apex, max_steering,
             screenshot_brake_id, screenshot_turnin_id, screenshot_throttle_id, screenshot_exit_id,
             entry_gear, apex_gear, exit_gear, timestamp)
            VALUES (@session, @lap, @corner, @entry, @apex, @exit,
                    @brake, @maxbrake, @espeed, @aspeed, @xspeed, @minspeed,
                    @trail, @throttle, @steering,
                    @ss_brake_id, @ss_turnin_id, @ss_throttle_id, @ss_exit_id,
                    @entry_gear, @apex_gear, @exit_gear, @ts)";

        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@session", _currentSessionId);
        cmd.Parameters.AddWithValue("@lap", pass.LapNumber);
        cmd.Parameters.AddWithValue("@corner", pass.CornerNumber);
        cmd.Parameters.AddWithValue("@entry", pass.EntryTime);
        cmd.Parameters.AddWithValue("@apex", pass.ApexTime);
        cmd.Parameters.AddWithValue("@exit", pass.ExitTime);
        cmd.Parameters.AddWithValue("@brake", pass.BrakePointDistance);
        cmd.Parameters.AddWithValue("@maxbrake", pass.MaxBrakePressure);
        cmd.Parameters.AddWithValue("@espeed", pass.EntrySpeed);
        cmd.Parameters.AddWithValue("@aspeed", pass.ApexSpeed);
        cmd.Parameters.AddWithValue("@xspeed", pass.ExitSpeed);
        cmd.Parameters.AddWithValue("@minspeed", pass.MinSpeed);
        cmd.Parameters.AddWithValue("@trail", pass.TrailBraking ? 1 : 0);
        cmd.Parameters.AddWithValue("@throttle", pass.ThrottleOnApex);
        cmd.Parameters.AddWithValue("@steering", pass.MaxSteering);
        cmd.Parameters.AddWithValue("@ss_brake_id", pass.ScreenshotBrakeId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ss_turnin_id", pass.ScreenshotTurnInId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ss_throttle_id", pass.ScreenshotThrottleId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ss_exit_id", pass.ScreenshotExitId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@entry_gear", pass.EntryGear);
        cmd.Parameters.AddWithValue("@apex_gear", pass.ApexGear);
        cmd.Parameters.AddWithValue("@exit_gear", pass.ExitGear);
        cmd.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }
    
    public List<CornerPassData> GetCornerPasses(int cornerNumber, int maxLaps)
    {
        var passes = new List<CornerPassData>();
        if (_connection == null) return passes;

        var sql = @"SELECT lap_number, corner_number, entry_time, exit_time,
                    brake_point_distance, max_brake_pressure, entry_speed, min_speed, exit_speed,
                    trail_braking, throttle_on_apex, max_steering,
                    screenshot_brake_id, screenshot_turnin_id, screenshot_throttle_id, screenshot_exit_id,
                    IFNULL(entry_gear, 0) AS entry_gear, IFNULL(apex_gear, 0) AS apex_gear, IFNULL(exit_gear, 0) AS exit_gear
                    FROM corner_passes WHERE corner_number = @corner
                    ORDER BY id DESC LIMIT @limit";

        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@corner", cornerNumber);
        cmd.Parameters.AddWithValue("@limit", maxLaps);
        using var reader = cmd.ExecuteReader();

        while (reader.Read())
        {
            passes.Add(new CornerPassData
            {
                LapNumber = reader.GetInt32(0),
                CornerNumber = reader.GetInt32(1),
                EntryTime = reader.GetFloat(2),
                ExitTime = reader.GetFloat(3),
                BrakePointDistance = reader.GetFloat(4),
                MaxBrakePressure = reader.GetFloat(5),
                EntrySpeed = reader.GetFloat(6),
                MinSpeed = reader.GetFloat(7),
                ExitSpeed = reader.GetFloat(8),
                TrailBraking = reader.GetInt32(9) == 1,
                ThrottleOnApex = reader.GetFloat(10),
                MaxSteering = reader.GetFloat(11),
                ScreenshotBrakeId = reader.IsDBNull(12) ? null : reader.GetString(12),
                ScreenshotTurnInId = reader.IsDBNull(13) ? null : reader.GetString(13),
                ScreenshotThrottleId = reader.IsDBNull(14) ? null : reader.GetString(14),
                ScreenshotExitId = reader.IsDBNull(15) ? null : reader.GetString(15),
                EntryGear = reader.GetInt32(16),
                ApexGear = reader.GetInt32(17),
                ExitGear = reader.GetInt32(18)
            });
        }
        return passes;
    }

    public List<CornerPassData> GetCornerPassesForSession(string trackName, int maxLaps)
    {
        var passes = new List<CornerPassData>();
        if (_connection == null) return passes;
        
        var sql = @"SELECT cp.lap_number, cp.corner_number, cp.entry_time, cp.exit_time,
                    cp.brake_point_distance, cp.max_brake_pressure, cp.entry_speed, cp.min_speed, cp.exit_speed,
                    cp.trail_braking, cp.throttle_on_apex, cp.max_steering,
                    IFNULL(cp.entry_gear, 0), IFNULL(cp.apex_gear, 0), IFNULL(cp.exit_gear, 0)
                    FROM corner_passes cp
                    JOIN sessions s ON cp.session_id = s.id
                    WHERE s.track = @track
                    ORDER BY cp.id DESC LIMIT @limit";

        using var cmd = new SQLiteCommand(sql, _connection);
        cmd.Parameters.AddWithValue("@track", trackName);
        cmd.Parameters.AddWithValue("@limit", maxLaps * 20);
        using var reader = cmd.ExecuteReader();

        while (reader.Read())
        {
            passes.Add(new CornerPassData
            {
                LapNumber = reader.GetInt32(0),
                CornerNumber = reader.GetInt32(1),
                EntryTime = reader.GetFloat(2),
                ExitTime = reader.GetFloat(3),
                BrakePointDistance = reader.GetFloat(4),
                MaxBrakePressure = reader.GetFloat(5),
                EntrySpeed = reader.GetFloat(6),
                MinSpeed = reader.GetFloat(7),
                ExitSpeed = reader.GetFloat(8),
                TrailBraking = reader.GetInt32(9) == 1,
                ThrottleOnApex = reader.GetFloat(10),
                MaxSteering = reader.GetFloat(11),
                EntryGear = reader.GetInt32(12),
                ApexGear = reader.GetInt32(13),
                ExitGear = reader.GetInt32(14)
            });
        }
        return passes;
    }
    
    #endregion

    #region Coach Settings

    /// <summary>
    /// Save a coach setting (prompt or responses) to local database.
    /// Marks as unsynced so it can be pushed to server later.
    /// </summary>
    public void SaveCoachSetting(string key, string value)
    {
        if (_connection == null) return;

        using var cmd = new SQLiteCommand(@"
            INSERT INTO coach_settings (setting_key, setting_value, updated_at, synced)
            VALUES (@key, @value, @now, 0)
            ON CONFLICT(setting_key) DO UPDATE SET
                setting_value = @value,
                updated_at = @now,
                synced = 0", _connection);
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Get a coach setting value by key. Returns null if not found.
    /// </summary>
    public string? GetCoachSetting(string key)
    {
        if (_connection == null) return null;

        using var cmd = new SQLiteCommand(
            "SELECT setting_value FROM coach_settings WHERE setting_key = @key", _connection);
        cmd.Parameters.AddWithValue("@key", key);
        var result = cmd.ExecuteScalar();
        return result as string;
    }

    /// <summary>
    /// Get all unsynced coach settings for pushing to server.
    /// Excludes ui_ prefixed settings (local-only UI preferences).
    /// </summary>
    public List<(string Key, string Value)> GetUnsyncedCoachSettings()
    {
        var results = new List<(string, string)>();
        if (_connection == null) return results;

        // Only the coach prompts, not local preferences (the coach lines are the user's own, see MainWindow.CoachTexts)
        using var cmd = new SQLiteCommand(
            @"SELECT setting_key, setting_value FROM coach_settings
              WHERE synced = 0 AND setting_key NOT LIKE 'ui_%'
              AND setting_key LIKE '%_system_prompt'", _connection);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            var value = reader.IsDBNull(1) ? "" : reader.GetString(1);
            results.Add((key, value));
        }
        return results;
    }

    /// <summary>
    /// Mark coach settings as synced after successful push to server.
    /// </summary>
    public void MarkCoachSettingsSynced(List<string> keys)
    {
        if (_connection == null || keys.Count == 0) return;

        var placeholders = string.Join(",", keys.Select((_, i) => $"@k{i}"));
        using var cmd = new SQLiteCommand(
            $"UPDATE coach_settings SET synced = 1 WHERE setting_key IN ({placeholders})", _connection);
        for (int i = 0; i < keys.Count; i++)
            cmd.Parameters.AddWithValue($"@k{i}", keys[i]);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Count unsynced coach settings for sync status display.
    /// Excludes ui_ prefixed settings (local-only UI preferences).
    /// </summary>
    public int GetUnsyncedCoachSettingsCount()
    {
        if (_connection == null) return 0;

        // Only the coach prompts, not local preferences
        using var cmd = new SQLiteCommand(
            @"SELECT COUNT(*) FROM coach_settings WHERE synced = 0 AND setting_key NOT LIKE 'ui_%'
              AND setting_key LIKE '%_system_prompt'", _connection);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    #endregion

    #region Coaching Translations

    /// <summary>
    /// Save a batch of coaching translations to local SQLite.
    /// Used when downloading a language pack from the server.
    /// </summary>
    public void SaveTranslations(string lang, List<(string Coach, string TriggerType, int VariantIndex, string Text, bool IsStatic, bool HasAudio, string? AudioFilename)> translations)
    {
        if (_connection == null) return;

        using var transaction = _connection.BeginTransaction();
        try
        {
            // Clear existing translations for this language
            using var delCmd = new SQLiteCommand(
                "DELETE FROM coaching_translations WHERE lang = @lang", _connection);
            delCmd.Parameters.AddWithValue("@lang", lang);
            delCmd.ExecuteNonQuery();

            foreach (var t in translations)
            {
                using var cmd = new SQLiteCommand(@"
                    INSERT INTO coaching_translations (coach, trigger_type, lang, variant_index, response_text, is_static, has_audio, audio_filename)
                    VALUES (@coach, @trigger, @lang, @idx, @text, @static, @audio, @filename)", _connection);
                cmd.Parameters.AddWithValue("@coach", t.Coach);
                cmd.Parameters.AddWithValue("@trigger", t.TriggerType);
                cmd.Parameters.AddWithValue("@lang", lang);
                cmd.Parameters.AddWithValue("@idx", t.VariantIndex);
                cmd.Parameters.AddWithValue("@text", t.Text);
                cmd.Parameters.AddWithValue("@static", t.IsStatic ? 1 : 0);
                cmd.Parameters.AddWithValue("@audio", t.HasAudio ? 1 : 0);
                cmd.Parameters.AddWithValue("@filename", (object?)t.AudioFilename ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    /// <summary>
    /// Get all coaching translations for a language from local cache.
    /// </summary>
    public List<(string Coach, string TriggerType, int VariantIndex, string Text, bool IsStatic, bool HasAudio, string? AudioFilename)> GetTranslations(string lang)
    {
        var results = new List<(string, string, int, string, bool, bool, string?)>();
        if (_connection == null) return results;

        using var cmd = new SQLiteCommand(@"
            SELECT coach, trigger_type, variant_index, response_text, is_static, has_audio, audio_filename
            FROM coaching_translations WHERE lang = @lang
            ORDER BY coach, trigger_type, variant_index", _connection);
        cmd.Parameters.AddWithValue("@lang", lang);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add((
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetInt32(4) == 1,
                reader.GetInt32(5) == 1,
                reader.IsDBNull(6) ? null : reader.GetString(6)
            ));
        }
        return results;
    }

    /// <summary>
    /// Get the locally cached version number for a language pack.
    /// Returns 0 if no pack is cached.
    /// </summary>
    public int GetLanguagePackVersion(string lang)
    {
        if (_connection == null) return 0;

        using var cmd = new SQLiteCommand(
            "SELECT version FROM language_pack_meta WHERE lang = @lang", _connection);
        cmd.Parameters.AddWithValue("@lang", lang);
        var result = cmd.ExecuteScalar();
        return result != null ? Convert.ToInt32(result) : 0;
    }

    /// <summary>
    /// Update the locally cached language pack version and metadata.
    /// </summary>
    public void SetLanguagePackVersion(string lang, int version, int audioCount = 0)
    {
        if (_connection == null) return;

        using var cmd = new SQLiteCommand(@"
            INSERT INTO language_pack_meta (lang, version, downloaded_at, audio_count)
            VALUES (@lang, @ver, @dt, @cnt)
            ON CONFLICT(lang) DO UPDATE SET version = @ver, downloaded_at = @dt, audio_count = @cnt", _connection);
        cmd.Parameters.AddWithValue("@lang", lang);
        cmd.Parameters.AddWithValue("@ver", version);
        cmd.Parameters.AddWithValue("@dt", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@cnt", audioCount);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Get list of all cached language packs with their versions.
    /// </summary>
    public List<(string Lang, int Version, string? DownloadedAt, int AudioCount)> GetCachedLanguagePacks()
    {
        var results = new List<(string, int, string?, int)>();
        if (_connection == null) return results;

        using var cmd = new SQLiteCommand(
            "SELECT lang, version, downloaded_at, audio_count FROM language_pack_meta", _connection);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add((
                reader.GetString(0),
                reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt32(3)
            ));
        }
        return results;
    }

    /// <summary>
    /// Delete a cached language pack (translations + metadata).
    /// </summary>
    public void DeleteLanguagePack(string lang)
    {
        if (_connection == null) return;

        using var cmd1 = new SQLiteCommand(
            "DELETE FROM coaching_translations WHERE lang = @lang", _connection);
        cmd1.Parameters.AddWithValue("@lang", lang);
        cmd1.ExecuteNonQuery();

        using var cmd2 = new SQLiteCommand(
            "DELETE FROM language_pack_meta WHERE lang = @lang", _connection);
        cmd2.Parameters.AddWithValue("@lang", lang);
        cmd2.ExecuteNonQuery();
    }

    /// <summary>Get user-customized responses that haven't been synced to the server yet.</summary>
    public List<(string Coach, string TriggerType, string Lang, string Text)> GetCustomResponses(string lang)
    {
        var results = new List<(string, string, string, string)>();
        if (_connection == null) return results;
        try
        {
            // Ensure table exists
            using var create = new SQLiteCommand(@"
                CREATE TABLE IF NOT EXISTS custom_responses (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    coach TEXT NOT NULL,
                    trigger_type TEXT NOT NULL,
                    lang TEXT NOT NULL,
                    response_text TEXT NOT NULL,
                    synced INTEGER DEFAULT 0,
                    created_at TEXT DEFAULT (datetime('now'))
                )", _connection);
            create.ExecuteNonQuery();

            using var cmd = new SQLiteCommand(
                "SELECT coach, trigger_type, lang, response_text FROM custom_responses WHERE lang = @lang AND synced = 0",
                _connection);
            cmd.Parameters.AddWithValue("@lang", lang);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetCustomResponses error: {ex.Message}");
        }
        return results;
    }

    /// <summary>Mark all custom responses for a language as synced.</summary>
    public void MarkCustomResponsesSynced(string lang)
    {
        if (_connection == null) return;
        try
        {
            using var cmd = new SQLiteCommand(
                "UPDATE custom_responses SET synced = 1 WHERE lang = @lang AND synced = 0", _connection);
            cmd.Parameters.AddWithValue("@lang", lang);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] MarkCustomResponsesSynced error: {ex.Message}");
        }
    }

    /// <summary>Save a user-customized response locally.</summary>
    public void SaveCustomResponse(string coach, string triggerType, string lang, string text)
    {
        if (_connection == null) return;
        try
        {
            using var create = new SQLiteCommand(@"
                CREATE TABLE IF NOT EXISTS custom_responses (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    coach TEXT NOT NULL,
                    trigger_type TEXT NOT NULL,
                    lang TEXT NOT NULL,
                    response_text TEXT NOT NULL,
                    synced INTEGER DEFAULT 0,
                    created_at TEXT DEFAULT (datetime('now'))
                )", _connection);
            create.ExecuteNonQuery();

            using var cmd = new SQLiteCommand(@"
                INSERT INTO custom_responses (coach, trigger_type, lang, response_text)
                VALUES (@coach, @trigger, @lang, @text)", _connection);
            cmd.Parameters.AddWithValue("@coach", coach);
            cmd.Parameters.AddWithValue("@trigger", triggerType);
            cmd.Parameters.AddWithValue("@lang", lang);
            cmd.Parameters.AddWithValue("@text", text);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] SaveCustomResponse error: {ex.Message}");
        }
    }

    #endregion

    #region Track/Car Selection & Local Lap Positions

    /// <summary>Get all distinct track names from local sessions.</summary>
    public List<string> GetDistinctTracks()
    {
        var tracks = new List<string>();
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT track FROM sessions WHERE track IS NOT NULL AND track != '' ORDER BY track";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                tracks.Add(reader.GetString(0));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetDistinctTracks error: {ex.Message}");
        }
        return tracks;
    }

    /// <summary>Get all distinct car names driven on a specific track.</summary>
    public List<string> GetCarsForTrack(string track)
    {
        var cars = new List<string>();
        if (string.IsNullOrEmpty(track)) return cars;
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT car FROM sessions WHERE track = @track AND car IS NOT NULL AND car != '' ORDER BY car";
            cmd.Parameters.AddWithValue("@track", track);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                cars.Add(reader.GetString(0));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetCarsForTrack error: {ex.Message}");
        }
        return cars;
    }

    /// <summary>Get the best valid lap across all sessions for a track+car combo.</summary>
    public (int SessionId, int LapNumber, float LapTime)? GetBestLapForTrackCar(string track, string car)
    {
        if (string.IsNullOrEmpty(track) || string.IsNullOrEmpty(car)) return null;
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT lt.session_id, lt.lap_number, lt.lap_time
                FROM lap_times lt JOIN sessions s ON lt.session_id = s.id
                WHERE s.track = @track AND s.car = @car AND lt.valid = 1 AND lt.lap_time > 0
                ORDER BY lt.lap_time ASC LIMIT 1";
            cmd.Parameters.AddWithValue("@track", track);
            cmd.Parameters.AddWithValue("@car", car);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
                return (reader.GetInt32(0), reader.GetInt32(1), reader.GetFloat(2));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetBestLapForTrackCar error: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// Get ALL valid laps driven on a specific track+variation (any car, any session).
    /// Returns laps sorted by lap_time ascending, with car name, session type, and session date.
    /// Used to populate the multi-column lap selector in Jack's circuit view.
    /// </summary>
    public List<TrackLapInfo> GetAllLapsForTrack(string track, string? trackVariation = null)
    {
        var laps = new List<TrackLapInfo>();
        if (string.IsNullOrEmpty(track)) return laps;
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrEmpty(trackVariation))
            {
                cmd.CommandText = @"SELECT lt.session_id, lt.lap_number, lt.lap_time,
                        s.car, s.session_type, s.started_at, s.game_name, s.server_id
                    FROM lap_times lt
                    JOIN sessions s ON lt.session_id = s.id
                    WHERE s.track = @track AND COALESCE(s.track_variation, '') = @variation
                          AND lt.valid = 1 AND lt.lap_time > 0
                    ORDER BY lt.lap_time ASC";
                cmd.Parameters.AddWithValue("@track", track);
                cmd.Parameters.AddWithValue("@variation", trackVariation);
            }
            else
            {
                cmd.CommandText = @"SELECT lt.session_id, lt.lap_number, lt.lap_time,
                        s.car, s.session_type, s.started_at, s.game_name, s.server_id
                    FROM lap_times lt
                    JOIN sessions s ON lt.session_id = s.id
                    WHERE s.track = @track AND lt.valid = 1 AND lt.lap_time > 0
                    ORDER BY lt.lap_time ASC";
                cmd.Parameters.AddWithValue("@track", track);
            }
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                laps.Add(new TrackLapInfo
                {
                    SessionId = reader.GetInt32(0),
                    LapNumber = reader.GetInt32(1),
                    LapTime = reader.GetFloat(2),
                    Car = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    SessionType = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    SessionDate = reader.IsDBNull(5) ? "" : reader.GetString(5),
                    GameName = reader.IsDBNull(6) ? "" : reader.GetString(6),
                    ServerSessionId = reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetValue(7)),
                });
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetAllLapsForTrack error: {ex.Message}");
        }
        return laps;
    }

    // Verschil tussen de hoogste lap_time van de juiste telemetry-ronde en de gemeten
    // rondetijd: op echte sessies p95 ~0,06 s, p99 ~0,22 s. Buurrondes liggen vaak ook
    // binnen 0,5 s, dus de duur beslist niet: lap_number - 1 blijft de regel, en we wijken
    // alleen af als die duidelijk niet past en lap_number zelf vrijwel exact.
    private const double LapDurationMismatch = 0.5;
    private const double LapDurationExact = 0.1;

    /// <summary>
    /// Vertaalt een lap_times-rondenummer naar de bijbehorende telemetry.lap.
    /// telemetry.lap is LapsCompleted tijdens de sample (0-based, de eerste ronde is 0),
    /// lap_times.lap_number is LapsCompleted nádat de ronde klaar is. Dezelfde fysieke
    /// ronde staat in telemetry dus onder lap_number - 1. We controleren dat met de
    /// rondeduur; alleen als lap_number - 1 duidelijk niet past en lap_number zelf wél,
    /// nemen we die. De opgeslagen data blijft ongemoeid, dus al gesynchroniseerde
    /// sessies werken zonder migratie.
    /// </summary>
    /// <param name="expectedLapTime">Rondetijd uit de rondelijst; null = opzoeken in lap_times.</param>
    public static int ResolveTelemetryLap(System.Data.Common.DbConnection conn,
        long sessionId, int lapNumber, double? expectedLapTime = null)
    {
        int primary = lapNumber - 1;

        if (expectedLapTime is not > 0)
        {
            using var ltCmd = conn.CreateCommand();
            ltCmd.CommandText = @"SELECT MIN(lap_time) FROM lap_times
                WHERE session_id = @sid AND lap_number = @lap AND lap_time > 0";
            ltCmd.Parameters.AddWithValue("@sid", sessionId);
            ltCmd.Parameters.AddWithValue("@lap", lapNumber);
            var v = ltCmd.ExecuteScalar();
            if (v is null or DBNull) return primary;
            expectedLapTime = Convert.ToDouble(v);
        }

        // Duur per kandidaat. De timer moet in die ronde bij ~0 beginnen: na de finish
        // blijft lap_time in AMS2 op de laatste rondetijd staan, en die "ronde" mag niet matchen.
        var diffs = new Dictionary<int, double>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT lap, MAX(lap_time), MIN(lap_time) FROM telemetry
                WHERE session_id = @sid AND lap IN (@primary, @lap) AND lap_time >= 0
                GROUP BY lap";
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@primary", primary);
            cmd.Parameters.AddWithValue("@lap", lapNumber);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetDouble(2) < 5)
                    diffs[reader.GetInt32(0)] = Math.Abs(reader.GetDouble(1) - expectedLapTime.Value);
            }
        }

        bool primaryOff = !diffs.TryGetValue(primary, out var dPrimary) || dPrimary > LapDurationMismatch;
        if (primaryOff && diffs.TryGetValue(lapNumber, out var dSame) && dSame <= LapDurationExact)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] Lap {sessionId}:{lapNumber} matcht telemetry-ronde {lapNumber} i.p.v. {primary} (duur)");
            return lapNumber;
        }
        return primary;
    }

    /// <summary>
    /// Get telemetry position data for a specific lap from local SQLite.
    /// <paramref name="lapNumber"/> is het lap_times-rondenummer (zoals in de rondelijst),
    /// niet telemetry.lap: de vertaling gebeurt hier via <see cref="ResolveTelemetryLap"/>.
    /// Returns cleaned points suitable for circuit rendering (ordered by lap_distance, duplicates removed).
    /// </summary>
    /// <summary>
    /// The trace of one lap. Found by when it ended (lap_times.timestamp) and how long it took, in the order it was driven;
    /// the telemetry's lap number only when that is not known. AMS2 does not count a lap after a visit to the garage, so its
    /// lap number can hold the way to the garage, the way out and two full laps; sorted by distance, as before 22 November
    /// 2026, those were woven into one trace that zigzagged between them and drew as a filled band (Barcelona, Dallara F309).
    /// Of what is left, the one run without a step back is the lap: the longest, or the one whose duration is the lap time.
    /// </summary>
    public List<LocalLapPositionPoint> GetLapPositionsLocal(int sessionId, int lapNumber, double? lapTime = null)
    {
        var points = new List<LocalLapPositionPoint>();
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();

            string? endStamp = null;
            using (var lt = conn.CreateCommand())
            {
                lt.CommandText = @"SELECT timestamp, lap_time FROM lap_times
                    WHERE session_id = @sid AND lap_number = @lap AND lap_time > 0 ORDER BY lap_time LIMIT 1";
                lt.Parameters.AddWithValue("@sid", sessionId);
                lt.Parameters.AddWithValue("@lap", lapNumber);
                using var r = lt.ExecuteReader();
                if (r.Read())
                {
                    endStamp = r.IsDBNull(0) ? null : r.GetString(0);
                    if (lapTime is not > 0 && !r.IsDBNull(1)) lapTime = r.GetDouble(1);
                }
            }

            const string Columns = @"world_pos_x, world_pos_z, lap_distance, speed,
                    throttle, brake, steering, gear, clutch,
                    tyre_temp_left_fl, tyre_temp_center_fl, tyre_temp_right_fl,
                    tyre_temp_left_fr, tyre_temp_center_fr, tyre_temp_right_fr,
                    tyre_temp_left_rl, tyre_temp_center_rl, tyre_temp_right_rl,
                    tyre_temp_left_rr, tyre_temp_center_rr, tyre_temp_right_rr,
                    brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr, timestamp";
            const string Usable = "world_pos_x IS NOT NULL AND world_pos_z IS NOT NULL AND lap_distance IS NOT NULL AND lap_distance > 0";

            var frames = new List<(LocalLapPositionPoint P, DateTime T)>();
            if (endStamp != null && lapTime is > 0
                && DateTime.TryParse(endStamp, System.Globalization.CultureInfo.InvariantCulture,
                       System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var endAt))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT {Columns} FROM telemetry WHERE session_id = @sid AND timestamp >= @from AND timestamp <= @to AND {Usable} ORDER BY id";
                cmd.Parameters.AddWithValue("@sid", sessionId);
                cmd.Parameters.AddWithValue("@from", endAt.AddSeconds(-lapTime.Value - 1.5).ToString("o", System.Globalization.CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("@to", endAt.AddSeconds(1.0).ToString("o", System.Globalization.CultureInfo.InvariantCulture));
                ReadFrames(cmd, frames);
            }
            if (frames.Count < 20)
            {
                frames.Clear();
                int telemetryLap = ResolveTelemetryLap(conn, sessionId, lapNumber, lapTime);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT {Columns} FROM telemetry WHERE session_id = @sid AND lap = @lap AND {Usable} ORDER BY id";
                cmd.Parameters.AddWithValue("@sid", sessionId);
                cmd.Parameters.AddWithValue("@lap", telemetryLap);
                ReadFrames(cmd, frames);
            }
            points = OneRun(frames, lapTime);

            // Completeness check: log warning if lap doesn't close
            if (points.Count >= 20)
            {
                var first = points[0];
                var last = points[^1];
                double gap = Math.Sqrt(Math.Pow(last.X - first.X, 2) + Math.Pow(last.Z - first.Z, 2));
                if (gap > 100)
                    System.Diagnostics.Debug.WriteLine($"[LocalStore] Lap {sessionId}:{lapNumber} may be incomplete (closing gap: {gap:F0}m, points: {points.Count})");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetLapPositionsLocal error: {ex.Message}");
        }
        return points;
    }

    private static void ReadFrames(System.Data.Common.DbCommand cmd, List<(LocalLapPositionPoint P, DateTime T)> frames)
    {
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            double D(int i) => reader.IsDBNull(i) ? 0 : reader.GetDouble(i);
            var p = new LocalLapPositionPoint
            {
                X = D(0), Z = D(1), Dist = D(2), Speed = D(3), Throttle = D(4), Brake = D(5), Steering = D(6),
                Gear = reader.IsDBNull(7) ? 0 : reader.GetInt32(7), Clutch = D(8),
                TyreTemps = new[]
                {
                    new[] { D(9), D(10), D(11) },   // FL: left/center/right
                    new[] { D(12), D(13), D(14) },  // FR
                    new[] { D(15), D(16), D(17) },  // RL
                    new[] { D(18), D(19), D(20) },  // RR
                },
                BrakeTemps = new[] { D(21), D(22), D(23), D(24) },
            };
            DateTime.TryParse(reader.IsDBNull(25) ? "" : reader.GetString(25), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at);
            frames.Add((p, at));
        }
    }

    /// <summary>
    /// The frames in the order driven, cut wherever the distance falls back (past the line, back to the garage); of the runs
    /// the one that covers the lap: the longest stretch of track, and of runs as long, the one whose duration is nearest the
    /// lap time. Inside it a sample that does not move on is left out, as before.
    /// </summary>
    internal static List<LocalLapPositionPoint> OneRun(List<(LocalLapPositionPoint P, DateTime T)> frames, double? lapTime)
    {
        var runs = new List<List<(LocalLapPositionPoint P, DateTime T)>>();
        List<(LocalLapPositionPoint P, DateTime T)>? run = null;
        foreach (var f in frames)
        {
            if (run == null || f.P.Dist < run[^1].P.Dist - 50) runs.Add(run = new());
            run.Add(f);
        }
        if (runs.Count == 0) return new();
        double Span(List<(LocalLapPositionPoint P, DateTime T)> r) => r.Max(x => x.P.Dist) - r.Min(x => x.P.Dist);
        double longest = runs.Max(Span);
        var full = runs.Where(r => Span(r) >= longest * 0.95).ToList();
        var pick = lapTime is > 0 && full.Count > 1
            ? full.OrderBy(r => Math.Abs((r[^1].T - r[0].T).TotalSeconds - lapTime.Value)).First()
            : full.Last();
        var points = new List<LocalLapPositionPoint>();
        double prev = -1;
        foreach (var (p, _) in pick)
        {
            if (p.Dist <= prev + 0.1) continue;
            prev = p.Dist;
            points.Add(p);
        }
        return points;
    }

    #endregion

    /// <summary>
    /// Alle schermafbeelding-id's uit deze database. Nodig bij het verwijderen van
    /// een account: de JPEG's staan in een gedeelde map, niet in de gebruikersmap.
    /// </summary>
    public List<string> GetScreenshotIds()
    {
        var ids = new List<string>();
        if (_connection == null) return ids;
        try
        {
            using var cmd = new SQLiteCommand(
                @"SELECT screenshot_brake_id, screenshot_turnin_id, screenshot_throttle_id, screenshot_exit_id
                  FROM corner_passes", _connection);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                for (var i = 0; i < 4; i++)
                {
                    if (!reader.IsDBNull(i) && reader.GetString(i) is { Length: > 0 } id)
                        ids.Add(id);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetScreenshotIds error: {ex.Message}");
        }
        return ids;
    }

    /// <summary>
    /// SQLite houdt gesloten verbindingen in een pool vast, en daarmee het bestand.
    /// Zonder dit kan een databasebestand niet verwijderd worden, ook niet na Close().
    /// </summary>
    public static void ReleaseFileHandles()
    {
        SQLiteConnection.ClearAllPools();
        // The read connections (CreateReadConnection) are pooled too and keep the file (and its -wal/-shm) open
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// Every telemetry row is saved on the UI thread, 20 times a second. With SQLite's default rollback journal each one was
    /// its own transaction: a journal file made and deleted and the disk flushed, 5.8 ms a row on the game PC (spikes to
    /// 90 ms), a tenth of every 50 ms tick and a hundred times all the coaching put together (measured 17 October 2026).
    /// A write-ahead log with synchronous NORMAL takes 0.3 ms: the rows go to the -wal file beside the database and are
    /// folded into it in the background. The database cannot be corrupted by a crash; a power cut may lose the last
    /// moments of telemetry. Readers (the sync, the dashboard, Jack's history) no longer wait for the writer either. The
    /// mode is kept in the file, so it is set once; failing (a read-only folder) leaves the old journal.
    /// </summary>
    private static void UseWriteAheadLog(SQLiteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] write-ahead log not set: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_connection != null) CloseWriter();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Close the database so the write-ahead log goes back into the file and the -wal and -shm files go: the pooled read
    /// connections first (a read-only connection cannot do that, and the last one to close is the one that would), then the
    /// log folded in, then this connection. A copy of telemetry.db alone is then the whole database.
    /// </summary>
    private void CloseWriter()
    {
        _insertTelemetry?.Dispose();
        _insertTelemetry = null;
        if (_connection == null) return;
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] checkpoint at close: {ex.Message}");
        }
        _connection.Close();
        _connection.Dispose();
        _connection = null;
    }
}

#region Data Models

/// <summary>
/// Complete telemetry record for database storage
/// Maps all relevant shared memory fields to the SQLite schema
/// </summary>
public class TelemetryRecord
{
    public int TyresOut { get; set; } = -1;
    public string? TrackLimitsJson { get; set; }

    // Position & Lap
    public int Lap { get; set; }
    public float LapDistance { get; set; }
    public int CurrentSector { get; set; }
    public bool LapInvalidated { get; set; }
    public int Position { get; set; }
    
    // Timing
    public float LapTime { get; set; }
    public float Sector1Time { get; set; }
    public float Sector2Time { get; set; }
    public float Sector3Time { get; set; }
    public float SplitAhead { get; set; }
    public float SplitBehind { get; set; }
    
    // Inputs
    public float Throttle { get; set; }
    public float Brake { get; set; }
    public float Steering { get; set; }
    public float Clutch { get; set; }
    public float Handbrake { get; set; }
    
    // Car State
    public float Speed { get; set; }
    public float Rpm { get; set; }
    public int Gear { get; set; }
    public float BoostAmount { get; set; }
    public float EngineTorque { get; set; }
    public float TurboBoost { get; set; }
    public float BrakeBias { get; set; }
    
    // Fuel
    public float FuelLevel { get; set; }
    
    // Motion / G-forces
    public float[]? LocalAcceleration { get; set; }
    public float[]? Orientation { get; set; }
    public float[]? WorldPosition { get; set; }
    public float[]? AngularVelocity { get; set; }
    public float[]? LocalVelocity { get; set; }
    
    // Tyres (FL, FR, RL, RR)
    public float[]? TyreTemp { get; set; }
    public float[]? TyreTempLeft { get; set; }
    public float[]? TyreTempCenter { get; set; }
    public float[]? TyreTempRight { get; set; }
    public float[]? TyreWear { get; set; }
    public float[]? TyrePressure { get; set; }
    public float[]? BrakeTemp { get; set; }
    public float[]? BrakeDamage { get; set; }
    public float[]? SuspensionDamage { get; set; }
    public float[]? SuspensionTravel { get; set; }
    public float[]? RideHeight { get; set; }
    public float[]? TyreRPS { get; set; }
    public uint[]? Terrain { get; set; }
    public float[]? TyreTreadTemp { get; set; }
    public float[]? TyreLayerTemp { get; set; }
    public float[]? TyreCarcassTemp { get; set; }
    public float[]? TyreRimTemp { get; set; }
    public float[]? TyreAirTemp { get; set; }
    public float[]? TyreHeight { get; set; }
    public float[]? WheelPosY { get; set; }
    public float[]? TyreSlipAngle { get; set; }
    public float[]? TyreLoad { get; set; }
    public float[]? TyreCamber { get; set; }
    public float[]? TyreAligningTorque { get; set; }
    public float SteeringShaftTorque { get; set; } = float.NaN;
    public float SteeringForceRaw { get; set; } = float.NaN;

    // Temperatures
    public float OilTemp { get; set; }
    public float WaterTemp { get; set; }
    public float AmbientTemp { get; set; }
    public float TrackTemp { get; set; }
    
    // Damage
    public float AeroDamage { get; set; }
    public float EngineDamage { get; set; }
    public int CrashState { get; set; }
    
    // Clutch
    public float ClutchTemp { get; set; }
    public float ClutchWear { get; set; }
    
    // Pit & Flags
    public int PitMode { get; set; }
    public int PitSchedule { get; set; }
    public int FlagColour { get; set; }
    public int FlagReason { get; set; }
    public int YellowFlagState { get; set; }

    // DRS/ERS
    public int DrsState { get; set; }
    public int ErsMode { get; set; }
    /// <summary>Hybrid battery 0 to 1, -1 when the game gives none (stored as NULL).</summary>
    public float BatteryCharge { get; set; } = -1f;
    public int ElectricMotorState { get; set; }
    /// <summary>Brake migration 0 to 2.5, -1 when none (stored as NULL).</summary>
    public float BrakeMigration { get; set; } = -1f;
    /// <summary>Hybrid motor map level, -1 when none (stored as NULL).</summary>
    public int MotorMap { get; set; } = -1;

    // Weather
    public float RainDensity { get; set; }
    public float SnowDensity { get; set; }
    public float WindSpeed { get; set; }

    // Wings
    public float WingFront { get; set; }
    public float WingRear { get; set; }

    // Sector benchmarks
    public float WorldFastestS1 { get; set; }
    public float WorldFastestS2 { get; set; }
    public float WorldFastestS3 { get; set; }
    public int NumSectors { get; set; }
}

public class SessionInfo
{
    public int Id { get; set; }
    public string Game { get; set; } = "";
    public string Track { get; set; } = "";
    public string TrackVariation { get; set; } = "";
    public string Car { get; set; } = "";
    public string SessionType { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public bool Synced { get; set; }
    public int RecordCount { get; set; }
}

public class SyncStats
{
    public int UnsyncedSessions { get; set; }
    public int UnsyncedTelemetry { get; set; }
    public int UnsyncedLapTimes { get; set; }
}

public class SyncSession
{
    public string ClientSessionId { get; set; } = "";
    public int LocalId { get; set; }
    public string Track { get; set; } = "";
    public string Car { get; set; } = "";
    public string SessionType { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string? EndedAt { get; set; }

    // Extended metadata
    public string? TrackVariation { get; set; }
    public string? CarClass { get; set; }
    public float TrackLength { get; set; }
    public string? GameName { get; set; }

    // Setup (basic)
    public float SetupBrakeBias { get; set; }
    public float SetupTyrePressureFL { get; set; }
    public float SetupTyrePressureFR { get; set; }
    public float SetupTyrePressureRL { get; set; }
    public float SetupTyrePressureRR { get; set; }
    public int SetupAntiLock { get; set; }
    public int SetupTractionControl { get; set; }

    // Setup (extended — aero, fuel, compounds, ride height, electronics)
    public float SetupWingFront { get; set; }
    public float SetupWingRear { get; set; }
    public float SetupFuelCapacity { get; set; }
    public float SetupFuelStart { get; set; }
    public string? SetupTyreCompoundFL { get; set; }
    public string? SetupTyreCompoundFR { get; set; }
    public string? SetupTyreCompoundRL { get; set; }
    public string? SetupTyreCompoundRR { get; set; }
    public float SetupRideHeightFL { get; set; }
    public float SetupRideHeightFR { get; set; }
    public float SetupRideHeightRL { get; set; }
    public float SetupRideHeightRR { get; set; }
    public int SetupErsMode { get; set; }
    public float SetupMaxRpm { get; set; }
    public int SetupNumGears { get; set; }

    // Weather (initial snapshot)
    public float WeatherAmbientTemp { get; set; }
    public float WeatherTrackTemp { get; set; }
    public float WeatherRainDensity { get; set; }
    public float WeatherWindSpeed { get; set; }

    // Weather (summary)
    public float WeatherAvgRain { get; set; }
    public float WeatherMaxRain { get; set; }
    public float WeatherAvgAmbientTemp { get; set; }
    public float WeatherMinAmbientTemp { get; set; }
    public float WeatherMaxAmbientTemp { get; set; }
    public float WeatherAvgTrackTemp { get; set; }
    public float WeatherAvgWindSpeed { get; set; }
}

public class SyncTelemetry
{
    public int LocalId { get; set; }
    public string Timestamp { get; set; } = "";
    
    // Position & Lap
    public int Lap { get; set; }
    public float LapDistance { get; set; }
    public int CurrentSector { get; set; }
    public int LapInvalidated { get; set; }
    public int Position { get; set; }
    /// <summary>AC and ACC's numberOfTyresOut (0..4); null where the game does not give it. The server's off-track measure.</summary>
    public int? TyresOut { get; set; }

    // Timing
    public float LapTime { get; set; }
    public float Sector1Time { get; set; }
    public float Sector2Time { get; set; }
    public float Sector3Time { get; set; }
    public float SplitAhead { get; set; }
    public float SplitBehind { get; set; }
    
    // Inputs
    public float Throttle { get; set; }
    public float Brake { get; set; }
    public float Steering { get; set; }
    public float Clutch { get; set; }
    public float Handbrake { get; set; }
    
    // Car State
    public float Speed { get; set; }
    public float Rpm { get; set; }
    public int Gear { get; set; }
    public float BoostAmount { get; set; }
    public float EngineTorque { get; set; }
    public float TurboBoost { get; set; }
    public float BrakeBias { get; set; }
    
    // Fuel
    public float FuelLevel { get; set; }
    
    // G-forces / Motion
    public float LocalAccelX { get; set; }
    public float LocalAccelY { get; set; }
    public float LocalAccelZ { get; set; }
    public float OrientationX { get; set; }
    public float OrientationY { get; set; }
    public float OrientationZ { get; set; }
    public float WorldPosX { get; set; }
    public float WorldPosY { get; set; }
    public float WorldPosZ { get; set; }
    public float AngularVelX { get; set; }
    public float AngularVelY { get; set; }
    public float AngularVelZ { get; set; }
    public float LocalVelX { get; set; }
    public float LocalVelY { get; set; }
    public float LocalVelZ { get; set; }
    
    // Tyres (FL/FR/RL/RR)
    public float TyreTempFl { get; set; }
    public float TyreTempFr { get; set; }
    public float TyreTempRl { get; set; }
    public float TyreTempRr { get; set; }
    public float TyreTempLeftFl { get; set; }
    public float TyreTempLeftFr { get; set; }
    public float TyreTempLeftRl { get; set; }
    public float TyreTempLeftRr { get; set; }
    public float TyreTempCenterFl { get; set; }
    public float TyreTempCenterFr { get; set; }
    public float TyreTempCenterRl { get; set; }
    public float TyreTempCenterRr { get; set; }
    public float TyreTempRightFl { get; set; }
    public float TyreTempRightFr { get; set; }
    public float TyreTempRightRl { get; set; }
    public float TyreTempRightRr { get; set; }
    public float TyreWearFl { get; set; }
    public float TyreWearFr { get; set; }
    public float TyreWearRl { get; set; }
    public float TyreWearRr { get; set; }
    public float TyrePressureFl { get; set; }
    public float TyrePressureFr { get; set; }
    public float TyrePressureRl { get; set; }
    public float TyrePressureRr { get; set; }
    public float BrakeTempFl { get; set; }
    public float BrakeTempFr { get; set; }
    public float BrakeTempRl { get; set; }
    public float BrakeTempRr { get; set; }
    public float BrakeDamageFl { get; set; }
    public float BrakeDamageFr { get; set; }
    public float BrakeDamageRl { get; set; }
    public float BrakeDamageRr { get; set; }
    public float SuspensionDamageFl { get; set; }
    public float SuspensionDamageFr { get; set; }
    public float SuspensionDamageRl { get; set; }
    public float SuspensionDamageRr { get; set; }
    public float SuspensionTravelFl { get; set; }
    public float SuspensionTravelFr { get; set; }
    public float SuspensionTravelRl { get; set; }
    public float SuspensionTravelRr { get; set; }
    public float RideHeightFl { get; set; }
    public float RideHeightFr { get; set; }
    public float RideHeightRl { get; set; }
    public float RideHeightRr { get; set; }
    public float TyreRpsFl { get; set; }
    public float TyreRpsFr { get; set; }
    public float TyreRpsRl { get; set; }
    public float TyreRpsRr { get; set; }
    public int TerrainFl { get; set; }
    public int TerrainFr { get; set; }
    public int TerrainRl { get; set; }
    public int TerrainRr { get; set; }
    public float TyreTreadTempFl { get; set; }
    public float TyreTreadTempFr { get; set; }
    public float TyreTreadTempRl { get; set; }
    public float TyreTreadTempRr { get; set; }
    public float TyreLayerTempFl { get; set; }
    public float TyreLayerTempFr { get; set; }
    public float TyreLayerTempRl { get; set; }
    public float TyreLayerTempRr { get; set; }
    public float TyreCarcassTempFl { get; set; }
    public float TyreCarcassTempFr { get; set; }
    public float TyreCarcassTempRl { get; set; }
    public float TyreCarcassTempRr { get; set; }
    public float TyreRimTempFl { get; set; }
    public float TyreRimTempFr { get; set; }
    public float TyreRimTempRl { get; set; }
    public float TyreRimTempRr { get; set; }
    public float TyreAirTempFl { get; set; }
    public float TyreAirTempFr { get; set; }
    public float TyreAirTempRl { get; set; }
    public float TyreAirTempRr { get; set; }
    public float TyreHeightFl { get; set; }
    public float TyreHeightFr { get; set; }
    public float TyreHeightRl { get; set; }
    public float TyreHeightRr { get; set; }
    public float WheelPosYFl { get; set; }
    public float WheelPosYFr { get; set; }
    public float WheelPosYRl { get; set; }
    public float WheelPosYRr { get; set; }

    // Temperatures
    public float OilTemp { get; set; }
    public float WaterTemp { get; set; }
    public float AmbientTemp { get; set; }
    public float TrackTemp { get; set; }

    // Damage
    public float AeroDamage { get; set; }
    public float EngineDamage { get; set; }
    public int CrashState { get; set; }

    // Clutch
    public float ClutchTemp { get; set; }
    public float ClutchWear { get; set; }

    // Pit & Flags
    public int PitMode { get; set; }
    public int PitSchedule { get; set; }
    public int FlagColour { get; set; }
    public int FlagReason { get; set; }
    public int YellowFlagState { get; set; }

    // DRS/ERS
    public int DrsState { get; set; }
    public int ErsMode { get; set; }

    // Weather
    public float RainDensity { get; set; }
    public float SnowDensity { get; set; }
    public float WindSpeed { get; set; }

    // Wings
    public float WingFront { get; set; }
    public float WingRear { get; set; }

    // Sector benchmarks
    public float WorldFastestS1 { get; set; }
    public float WorldFastestS2 { get; set; }
    public float WorldFastestS3 { get; set; }
    public int NumSectors { get; set; }
}

public class SyncLapTime
{
    public int LocalId { get; set; }
    public int LapNumber { get; set; }
    public float LapTime { get; set; }
    public float? Sector1 { get; set; }
    public float? Sector2 { get; set; }
    public float? Sector3 { get; set; }
    public bool Valid { get; set; }
    public string Timestamp { get; set; } = "";
}

/// <summary>
/// Telemetry position point for local lap rendering.
/// Maps to CircuitTopViewRenderer.LapPoint in the App project.
/// </summary>
public class LocalLapPositionPoint
{
    public double X { get; set; }
    public double Z { get; set; }
    public double Dist { get; set; }
    public double Speed { get; set; }
    public double Throttle { get; set; }
    public double Brake { get; set; }
    public double Steering { get; set; }
    public int Gear { get; set; }
    public double Clutch { get; set; }
    /// <summary>Tyre temps: [4 corners][3 zones: left/center/right]. FL=0, FR=1, RL=2, RR=3.</summary>
    public double[][]? TyreTemps { get; set; }
    /// <summary>Brake temps: [FL, FR, RL, RR].</summary>
    public double[]? BrakeTemps { get; set; }
}

/// <summary>
/// Lap info for the all-track lap selector (any car, any session on a track).
/// </summary>
public class TrackLapInfo
{
    public int SessionId { get; set; }
    public int LapNumber { get; set; }
    public float LapTime { get; set; }
    public string Car { get; set; } = "";
    public string SessionType { get; set; } = "";
    public string SessionDate { get; set; } = "";
    public string GameName { get; set; } = "";
    public string PlayerName { get; set; } = "";
    /// <summary>The server's id of this session when it was uploaded, else 0 (GetAllLapsForTrack).</summary>
    public int ServerSessionId { get; set; }
    /// <summary>A lap from this PC's own database (the Jack tab loads it locally, tag "local:session:lap").</summary>
    public bool Local { get; set; }
}

#endregion
