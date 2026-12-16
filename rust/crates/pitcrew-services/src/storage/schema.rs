//! The schema of `telemetry.db`, text for text as the C# has it (`CreateTables` and the `Ensure...Tables` of the
//! partials). SQLite keeps the text of a `CREATE TABLE` in `sqlite_master`, so the spaces, the comments and the
//! line ends are part of the file both apps share: written out of the C# sources by a script
//! (`testdata/extract_schema.py`), not by hand. The C# sources have Windows line ends and a verbatim string keeps
//! them; Rust reads a line end in a string as `\n` whatever the file has, so [`crlf`] puts them back.

/// The text with the line ends of the C# source files (CR LF).
pub fn crlf(sql: &str) -> String {
    sql.replace('\n', "\r\n")
}

/// `LocalTelemetryStore.cs`, `CreateTables`.
pub const MAIN_SCHEMA: &str = r#"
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
        "#;

/// `LocalTelemetryStore.cs`, `MigrateIfNeeded`.
pub const RATINGS_SCHEMA: &str = r#"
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
            "#;

/// `LocalTelemetryStore.cs`, `GetCustomResponses`.
pub const CUSTOM_RESPONSES_SCHEMA: &str = r#"
                CREATE TABLE IF NOT EXISTS custom_responses (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    coach TEXT NOT NULL,
                    trigger_type TEXT NOT NULL,
                    lang TEXT NOT NULL,
                    response_text TEXT NOT NULL,
                    synced INTEGER DEFAULT 0,
                    created_at TEXT DEFAULT (datetime('now'))
                )"#;

/// `LocalTelemetryStore.Drift.cs`, `EnsureDriftTables`.
pub const DRIFT_SCHEMA: &str = r#"
            CREATE TABLE IF NOT EXISTS drift_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                external_ref TEXT NOT NULL UNIQUE,
                session_id INTEGER,
                game_name TEXT,
                track_name TEXT,
                car_name TEXT,
                total_points REAL NOT NULL DEFAULT 0,
                best_chain_points REAL NOT NULL DEFAULT 0,
                chains_banked INTEGER NOT NULL DEFAULT 0,
                chains_lost INTEGER NOT NULL DEFAULT 0,
                transitions INTEGER NOT NULL DEFAULT 0,
                spins INTEGER NOT NULL DEFAULT 0,
                hits INTEGER NOT NULL DEFAULT 0,
                drift_seconds REAL NOT NULL DEFAULT 0,
                duration_seconds REAL NOT NULL DEFAULT 0,
                avg_angle REAL NOT NULL DEFAULT 0,
                max_angle REAL NOT NULL DEFAULT 0,
                max_speed_kmh REAL NOT NULL DEFAULT 0,
                bonus_points REAL NOT NULL DEFAULT 0,
                near_misses INTEGER NOT NULL DEFAULT 0,
                full_360s INTEGER NOT NULL DEFAULT 0,
                tandem_seconds REAL NOT NULL DEFAULT 0,
                closest_wall REAL,
                parts_lost INTEGER NOT NULL DEFAULT 0,
                crashes INTEGER NOT NULL DEFAULT 0,
                damage_points REAL NOT NULL DEFAULT 0,
                started_at TEXT NOT NULL,
                synced INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_drift_runs_track ON drift_runs(track_name, game_name);"#;

/// `LocalTelemetryStore.Modes.cs`, `EnsureModeTables`.
pub const MODE_SCHEMA: &str = r#"
            CREATE TABLE IF NOT EXISTS destruction_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER,
                game_name TEXT,
                track_name TEXT,
                car_name TEXT,
                destruction_points REAL NOT NULL DEFAULT 0,
                style_points REAL NOT NULL DEFAULT 0,
                best_combo_points REAL NOT NULL DEFAULT 0,
                tricks INTEGER NOT NULL DEFAULT 0,
                jumps INTEGER NOT NULL DEFAULT 0,
                flips INTEGER NOT NULL DEFAULT 0,
                rolls INTEGER NOT NULL DEFAULT 0,
                parts_lost INTEGER NOT NULL DEFAULT 0,
                crushes INTEGER NOT NULL DEFAULT 0,
                rollovers INTEGER NOT NULL DEFAULT 0,
                longest_air REAL NOT NULL DEFAULT 0,
                highest_air REAL NOT NULL DEFAULT 0,
                max_destruction REAL NOT NULL DEFAULT 0,
                duration_seconds REAL NOT NULL DEFAULT 0,
                damage_dealt REAL NOT NULL DEFAULT 0,
                cars_wrecked INTEGER NOT NULL DEFAULT 0,
                started_at TEXT NOT NULL,
                external_ref TEXT,
                synced INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_destruction_runs_track ON destruction_runs(track_name, game_name);
            CREATE TABLE IF NOT EXISTS rally_stages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER,
                game_name TEXT,
                track_name TEXT,
                car_name TEXT,
                stage_time REAL NOT NULL,
                distance REAL NOT NULL DEFAULT 0,
                stage_length REAL,
                avg_speed_kmh REAL NOT NULL DEFAULT 0,
                top_speed_kmh REAL NOT NULL DEFAULT 0,
                hits INTEGER NOT NULL DEFAULT 0,
                worst_condition INTEGER NOT NULL DEFAULT 0,
                game_timed INTEGER NOT NULL DEFAULT 0,
                splits TEXT NOT NULL DEFAULT '[]',
                started_at TEXT NOT NULL,
                external_ref TEXT,
                synced INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_rally_stages_track ON rally_stages(game_name, track_name);"#;

/// `LocalTelemetryStore.Coach.cs`, `EnsureCoachTables`.
pub const COACH_SCHEMA: &str = r#"
            CREATE TABLE IF NOT EXISTS coach_track_maps (
                game TEXT NOT NULL,
                track TEXT NOT NULL,
                variation TEXT NOT NULL,
                map_json TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (game, track, variation)
            );"#;

/// `LocalTelemetryStore.Practice.cs`, `EnsurePracticeTables`.
pub const PRACTICE_SCHEMA: &str = r#"
            CREATE TABLE IF NOT EXISTS coach_focus (
                game TEXT NOT NULL,
                track TEXT NOT NULL,
                variation TEXT NOT NULL,
                car TEXT NOT NULL,
                session_id INTEGER,
                turn_number INTEGER NOT NULL,
                finding TEXT NOT NULL,
                rung INTEGER NOT NULL,
                saved_at TEXT NOT NULL,
                PRIMARY KEY (game, track, variation, car)
            );
            CREATE TABLE IF NOT EXISTS coach_focus_plan (
                game TEXT NOT NULL,
                track TEXT NOT NULL,
                variation TEXT NOT NULL,
                car TEXT NOT NULL,
                session_id INTEGER NOT NULL,
                points TEXT NOT NULL,
                saved_at TEXT NOT NULL,
                PRIMARY KEY (game, track, variation, car)
            );"#;

/// `LocalTelemetryStore.Memory.cs`, `EnsureMemoryTables`.
pub const MEMORY_SCHEMA: &str = r#"
            CREATE TABLE IF NOT EXISTS coach_notes (
                session_id INTEGER PRIMARY KEY,
                finish_rank INTEGER,
                grid_rank INTEGER,
                field_size INTEGER,
                class_name TEXT,
                setup_step TEXT,
                saved_at TEXT NOT NULL
            );"#;

/// `LocalTelemetryStore.AiLaps.cs`, `EnsureAiLapTables`.
pub const AI_LAP_SCHEMA: &str = r#"
            CREATE TABLE IF NOT EXISTS ai_laps (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER,
                recorded_at TEXT NOT NULL,
                session_type TEXT,
                track_name TEXT,
                track_variation TEXT,
                car_class TEXT,
                car_name TEXT,
                driver_name TEXT NOT NULL,
                is_player INTEGER NOT NULL DEFAULT 0,
                lap INTEGER NOT NULL,
                lap_time REAL NOT NULL,
                invalid INTEGER NOT NULL DEFAULT 0,
                pit_lap INTEGER NOT NULL DEFAULT 0,
                seen_whole INTEGER NOT NULL DEFAULT 0,
                traffic REAL,
                position INTEGER,
                rain_density REAL,
                ambient_temp REAL,
                track_temp REAL,
                ai_file TEXT,
                ai_file_written_at TEXT,
                ai_ambiguous INTEGER NOT NULL DEFAULT 0,
                race_skill REAL,
                qualifying_skill REAL,
                consistency REAL,
                avoidance_of_mistakes REAL,
                skills TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_ai_laps_session ON ai_laps(session_id);
            CREATE INDEX IF NOT EXISTS idx_ai_laps_combo ON ai_laps(track_name, track_variation, car_class);
            CREATE TABLE IF NOT EXISTS ai_duels (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER,
                recorded_at TEXT NOT NULL,
                track_name TEXT,
                track_variation TEXT,
                car_class TEXT,
                lap INTEGER NOT NULL,
                attacker TEXT NOT NULL,
                defender TEXT NOT NULL,
                attacker_is_player INTEGER NOT NULL DEFAULT 0,
                defender_is_player INTEGER NOT NULL DEFAULT 0,
                gap_before REAL NOT NULL,
                gap_after REAL NOT NULL,
                passed INTEGER NOT NULL,
                attacker_lap REAL,
                defender_lap REAL,
                pit INTEGER NOT NULL DEFAULT 0,
                invalid INTEGER NOT NULL DEFAULT 0,
                attacker_aggression REAL,
                attacker_race_skill REAL,
                defender_defending REAL,
                defender_race_skill REAL,
                attacker_file TEXT,
                defender_file TEXT,
                attacker_skills TEXT,
                defender_skills TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_ai_duels_session ON ai_duels(session_id);"#;

