//! The golden request tour: every method of the server connection that sends a request, with fixed inputs, against
//! the loopback test server. What arrives must be, request for request, what the C# client sent on the same tour
//! (`testdata/golden_requests.txt`, written by `testdata/GoldenGenerator.cs`): method, path and query, the
//! headers the client chooses itself, and the body (unpacked when it went with gzip).

use std::collections::BTreeMap;
use std::sync::Arc;

use serde::Serialize;

use pitcrew_core::setup::{Axle, SetupCapabilityCar, SetupCapabilityState, SetupParam};

use super::bug_report::{BugReportPayload, ContextValue, CrashInfo};
use super::client_sync::ScreenshotLoader;
use super::test_server::TestServer;
use super::*;

/// The app of the tour: version 0.8.8, as the generator's.
struct TourHost;

impl ApiHost for TourHost {
    fn app_version(&self) -> Option<(u32, u32, u32)> {
        Some((0, 8, 8))
    }
}

struct NoShots;

impl ScreenshotLoader for NoShots {
    fn load_screenshot_bytes(&self, _id: &str) -> Option<Vec<u8>> {
        None
    }
}

/// The C#'s `DebugFrame` as the tour fills it: snake_case, a null left out.
#[derive(Serialize, Default)]
struct DebugFrame {
    lap_invalidated: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    lap_validity_known: Option<bool>,
    tyres_out: i32,
    frame_type: String,
    wall_clock: String,
    elapsed_seconds: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    track_name: Option<String>,
    speed_kph: f32,
    rpm: f32,
    max_rpm: f32,
    gear: i32,
    throttle: f32,
    brake: f32,
    steering: f32,
    laps_completed: i32,
    lap_distance: f32,
    current_lap_time: f32,
    last_lap_time: f32,
    best_lap_time: f32,
    position: i32,
    num_participants: i32,
    fuel_level: f32,
    fuel_capacity: f32,
    #[serde(skip_serializing_if = "Option::is_none")]
    tyre_temp: Option<Vec<f32>>,
    is_racing: bool,
    version: u32,
    #[serde(skip_serializing_if = "Option::is_none")]
    diag_message: Option<String>,
}

#[derive(Serialize)]
struct Bet {
    amount: i32,
    note: Option<String>,
    odds: f64,
    big: f64,
    name: &'static str,
}

#[derive(Serialize)]
struct Entry {
    rounds: Vec<i32>,
    wet: bool,
}

#[derive(Serialize)]
struct AudioSettings {
    mic_gain: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    device: Option<String>,
    noise_gate: bool,
}

struct Tour {
    server: TestServer,
    lines: Vec<String>,
}

impl Tour {
    /// One step: the answers to play, the call, and what arrived.
    fn step(&mut self, name: &str, answers: &[(u16, &str)], act: impl FnOnce()) {
        for (status, body) in answers {
            self.server.push(*status, body);
        }
        self.lines.push(format!("# {name}"));
        act();
        self.lines.extend(self.server.take_lines());
        self.server.clear_script();
    }
}

fn frame1() -> TelemetryPayload {
    TelemetryPayload {
        timestamp: Some("2026-10-15T15:19:00Z".into()),
        lap: 3,
        lap_distance: 1234.5,
        current_sector: 1,
        position: 4,
        tyres_out: Some(2),
        lap_time: 61.25,
        sector1_time: Some(20.5),
        throttle: 0.75,
        brake: 0.0,
        steering: -0.125,
        speed: 71.25,
        rpm: 7250.0,
        gear: 4,
        fuel_level: 0.5,
        ..Default::default()
    }
}

fn frame2() -> TelemetryPayload {
    TelemetryPayload { lap: 3, lap_distance: 1240.0, speed: 16777216.0, throttle: 1.0, ..Default::default() }
}

fn rows() -> Vec<SyncTelemetry> {
    vec![
        SyncTelemetry { local_id: 11, timestamp: "2026-10-15T15:19:00.1000000Z".into(), lap: 1, lap_distance: 10.5, speed: 50.0, ..Default::default() },
        SyncTelemetry {
            local_id: 10,
            timestamp: "2026-10-15T15:19:00.0000000Z".into(),
            lap: 1,
            lap_distance: 5.25,
            tyres_out: Some(0),
            ..Default::default()
        },
    ]
}

#[test]
fn the_tour_sends_what_the_csharp_client_sends() {
    let mut tour = Tour { server: TestServer::start(), lines: Vec::new() };
    let url = tour.server.url();
    let scratch = std::env::temp_dir().join(format!("pitcrew-tour-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&scratch);
    let api = PitCrewApiClient::with_host(Arc::new(TourHost));
    api.set_base_url(&url);
    let api = &api;
    let t = &mut tour;

    // ── Before the login ──
    t.step("TestConnection", &[(200, r#"{"status":"ok"}"#)], || {
        assert!(api.test_connection());
    });
    t.step("Register", &[(200, r#"{"user_id":7,"message":"ok"}"#)], || {
        let result = api.register("ann", "ann@example.test", "pw-1");
        assert!(result.success && result.user_id == 7);
    });
    t.step("Login", &[(200, r#"{"token":"tok-abc123","username":"ann","user_id":7,"display_name":"Ann"}"#)], || {
        assert!(api.login("ann", "pw-1", None).success);
    });
    assert_eq!(api.display_name(), "Ann");

    // ── Update, ratings, analysis ──
    t.step("CheckForUpdate", &[], || drop(api.check_for_update()));
    t.step("GetRatings", &[], || drop(api.get_ratings()));
    t.step("RunAnalysisAll", &[], || drop(api.run_analysis_all()));

    // ── Dashboard ──
    t.step("GetStats", &[], || drop(api.get_stats()));
    t.step("GetProfile", &[], || drop(api.get_profile()));
    t.step("GetTrackCarCombos", &[], || drop(api.get_track_car_combos()));
    t.step("GetSessionsList", &[], || drop(api.get_sessions_list()));
    t.step("GetAnalysis", &[], || drop(api.get_analysis(12)));
    t.step("RunAnalysis", &[], || assert!(api.run_analysis(12)));
    t.step("GetCoachAdvice", &[], || drop(api.get_coach_advice("jack", 12)));
    t.step("GetCornerAnalysis screenshots", &[], || drop(api.get_corner_analysis(12, true)));
    t.step("GetCornerAnalysis", &[], || drop(api.get_corner_analysis(12, false)));
    t.step("GetCornerTraces", &[], || drop(api.get_corner_traces(12, 3, "best")));

    // ── Sessions and telemetry ──
    t.step("CreateSession", &[(200, r#"{"session_id":41}"#)], || {
        let session = SyncSession {
            track: "Spa-Francorchamps".into(),
            car: "Porsche 963 & Co".into(),
            session_type: "Race".into(),
            game_name: Some("AMS2".into()),
            car_class: Some("LMDh".into()),
            track_length: 7004.5,
            setup_brake_bias: 56.5,
            setup_anti_lock: 3,
            setup_tyre_compound_fl: Some("Soft".into()),
            setup_max_rpm: 1e7,
            weather_ambient_temp: 12345678.0,
            weather_track_temp: 0.00001,
            weather_rain_density: 123456790.0,
            started_at: "2026-10-15T15:18:49.6930000Z".into(),
            ..Default::default()
        };
        let result = api.create_session(&session, Some("c-1"), None);
        assert!(result.success && result.session_id == 41);
    });
    t.step("SendTelemetry", &[], || assert!(api.send_telemetry(41, &mut frame1())));
    t.step("SendTelemetryBatch payloads", &[(200, r#"{"count":2}"#)], || {
        assert_eq!(api.send_telemetry_batch(41, &[frame1(), frame2()], None), Ok(true));
    });
    t.step("SendTelemetryBatch rows", &[(200, r#"{"count":2}"#)], || {
        assert_eq!(api.send_sync_telemetry_batch(41, &rows(), None), Ok(true));
    });
    t.step("SendPreparedTelemetryBatch", &[(200, r#"{"count":2}"#)], || {
        let batch = api.prepare_telemetry_batch(41, &rows()).unwrap();
        assert_eq!(batch.row_ids, [10, 11]);
        assert_eq!(api.send_prepared_telemetry_batch(&batch, None), Ok(true));
    });
    t.step("CompleteSessionUpload", &[], || assert_eq!(api.complete_session_upload(41, None), Ok(true)));
    t.step("SendDebugBatch", &[], || {
        let frame = DebugFrame {
            tyres_out: -1,
            frame_type: "telemetry".into(),
            wall_clock: "2026-10-15T15:19:00".into(),
            elapsed_seconds: 1.5,
            track_name: Some("Spa".into()),
            speed_kph: 120.5,
            rpm: 7000.0,
            gear: 4,
            tyre_temp: Some(vec![80.0, 81.5, 79.0, 78.0]),
            is_racing: true,
            version: 7,
            diag_message: Some("hi".into()),
            ..Default::default()
        };
        assert!(api.send_debug_batch("key-1", &[frame]));
    });
    t.step("SubmitBugReport", &[(200, r#"{"reference":"BR-00042"}"#)], || {
        let payload = BugReportPayload {
            kind: "bug".into(),
            area: "ui".into(),
            title: "Knop <kapot>".into(),
            description: "Regel 1\nRegel 2".into(),
            steps: String::new(),
            app_version: "0.8.8".into(),
            os_info: "Windows 11".into(),
            language: "nl".into(),
            game: "AMS2".into(),
            context: vec![
                ("laps".into(), ContextValue::Int(3)),
                ("wet".into(), ContextValue::Bool(true)),
                ("note".into(), ContextValue::Null),
                ("ratio".into(), ContextValue::Float(1.5)),
                ("name".into(), ContextValue::Text("é".into())),
            ],
            crash: Some(CrashInfo {
                r#type: "System.Exception".into(),
                message: "boom".into(),
                stack: "at X".into(),
                at: "2026-10-15 15:00:00".into(),
                version: "0.8.7".into(),
                origin: "UI".into(),
            }),
            logs: vec![("sync.log".into(), "a\nb".into())],
            screenshot_jpeg: Some(vec![0xFF, 0xD8, 0x00, 0x01]),
        };
        let result = api.submit_bug_report(&payload, None);
        assert!(result.success);
        assert_eq!(result.reference, "BR-00042");
    });

    // ── Sync ──
    let laps = vec![
        SyncLapTime { local_id: 1, lap_number: 1, lap_time: 83.457, sector1: Some(27.5), valid: true, ..Default::default() },
        SyncLapTime { local_id: 2, lap_number: 2, lap_time: 84.0, valid: false, ..Default::default() },
    ];
    t.step("SyncSession", &[(200, r#"{"session_id":42}"#), (200, r#"{"count":2}"#)], || {
        let session = SyncSession {
            client_session_id: "c-2".into(),
            local_id: 5,
            track: "Monza".into(),
            car: "BMW M4".into(),
            session_type: "Practice".into(),
            started_at: "2026-10-16 10:00:00".into(),
            ended_at: Some("2026-10-16T10:30:00.5+02:00".into()),
            track_length: 5793.0,
            game_name: Some("LMU".into()),
            setup_fuel_start: 40.25,
            ..Default::default()
        };
        let result = api.sync_session(&session, &rows(), &laps, None).unwrap();
        assert!(result.success);
        assert_eq!((result.server_session_id, result.telemetry_synced, result.lap_times_synced), (42, 2, 2));
        assert_eq!(result.synced_lap_ids, [1, 2]);
    });
    t.step("SendLapTime", &[], || assert!(api.send_lap_time(42, &laps[0])));
    t.step("PullSessions", &[], || drop(api.pull_sessions(None)));
    t.step("PullTelemetry", &[], || drop(api.pull_telemetry(42, 0, 200, None, None)));
    t.step("PullTelemetry cursor", &[], || drop(api.pull_telemetry(42, 400, 100, None, Some(9_000_000_000))));
    t.step("PullLapTimes", &[], || drop(api.pull_lap_times(42, None)));

    let pass = CornerPassData {
        session_id: 42,
        lap_number: 2,
        corner_number: 5,
        entry_time: 10.5,
        apex_time: 12.25,
        exit_time: 14.0,
        brake_point_distance: 105.5,
        max_brake_pressure: 0.9,
        brake_duration: 1.5,
        entry_speed: 210.0,
        apex_speed: 95.5,
        exit_speed: 130.0,
        min_speed: 94.0,
        entry_gear: 6,
        apex_gear: 3,
        exit_gear: 4,
        trail_braking: true,
        throttle_on_apex: 0.2,
        max_steering: 0.6,
        coasting_duration: 0.1,
        ..Default::default()
    };
    t.step("SyncCornerPasses", &[], || assert!(api.sync_corner_passes(42, std::slice::from_ref(&pass), &NoShots)));
    t.step("SendCornerPasses", &[], || assert_eq!(api.send_corner_passes(42, std::slice::from_ref(&pass)), CornerUpload::Sent));
    t.step("DeleteSession", &[], || assert_eq!(api.delete_session(42, None), Ok((200, None))));

    // ── Generic calls ──
    t.step("GetJson", &[], || drop(api.get_json("/api/betting/books?open=1")));
    t.step("GetJsonWithStatus", &[], || assert_eq!(api.get_json_with_status("/api/betting/wallet").0, 200));
    t.step("PostJsonWithStatus", &[], || {
        let bet = Bet { amount: 5, note: None, odds: 1.5, big: 1e15, name: "x" };
        assert_eq!(api.post_json_with_status("/api/betting/bets", &bet).0, 200);
    });
    t.step("PostJson", &[], || assert!(api.post_json_payload("/api/championship/enter", &Entry { rounds: vec![1, 2], wet: true }).0));

    // ── Account ──
    t.step("ChangeUsername", &[(200, r#"{"token":"tok-def456","username":"ann2"}"#)], || {
        assert_eq!(api.change_username("ann2"), (true, None, None));
    });
    assert_eq!(api.username().as_deref(), Some("ann2"));
    t.step("SetDisplayName", &[(200, r#"{"display_name":"Ann Two"}"#)], || assert!(api.set_display_name("Ann Two").0));
    t.step("GetRecoveryCodesLeft", &[(200, r#"{"remaining":4}"#)], || assert_eq!(api.get_recovery_codes_left(), Some(4)));
    t.step("MakeRecoveryCodes", &[(200, r#"{"codes":["a","b"]}"#)], || {
        assert_eq!(api.make_recovery_codes("pw-1"), (Some(vec!["a".to_string(), "b".to_string()]), None));
    });
    t.step("RefreshDisplayName", &[(200, r#"{"display_name":"Ann Two"}"#)], || {
        assert_eq!(api.refresh_display_name().as_deref(), Some("Ann Two"));
    });
    t.step("GetSteamLinkUrl", &[], || drop(api.get_steam_link_url("nl")));
    t.step("GetSteamName", &[], || drop(api.get_steam_name()));
    t.step("UnlinkSteam", &[], || assert!(api.unlink_steam()));

    // ── Coach management ──
    t.step("GetCoachPrompt", &[], || drop(api.get_coach_prompt("Jack")));
    t.step("SaveCoachPrompt", &[], || assert!(api.save_coach_prompt("Jack", "Be \"kind\" <b>")));
    t.step("GetCoachResponses", &[], || drop(api.get_coach_responses("Carlo")));
    t.step("SaveCoachResponses", &[], || {
        let responses: BTreeMap<&str, Vec<&str>> = BTreeMap::from([("nl", vec!["Goed zo", "Rem later"])]);
        assert!(api.save_coach_responses("Carlo", &responses));
    });
    t.step("GetSetupAdvice", &[], || drop(api.get_setup_advice(12)));
    t.step("GetLapPositions", &[], || drop(api.get_lap_positions(12, "best")));

    // ── Laps, tracks, leaderboards ──
    t.step("GetGlobalFastestLap all", &[], || {
        drop(api.get_global_fastest_lap("Spa Francorchamps", Some("Porsche 963"), Some("AMS2"), Some("Grand Prix"), true, Some(false)));
    });
    t.step("GetGlobalFastestLap", &[], || drop(api.get_global_fastest_lap("Spa", None, None, None, false, None)));
    t.step("GetReferenceLap", &[], || drop(api.get_reference_lap("AMS2", "Spa", "GP", "Porsche 963")));
    t.step("GetCarLimitsJson", &[], || assert_eq!(api.get_car_limits_json().as_deref(), Some("{}")));
    t.step("GetTrackInsights", &[], || drop(api.get_track_insights(&[("AMS2", "Spa", "GP"), ("LMU", "Spa", "")])));
    t.step("GetAllTracks", &[], || drop(api.get_all_tracks()));
    t.step("GetTrackLaps", &[], || drop(api.get_track_laps("Spa", Some("GP"), Some("Porsche 963"))));
    t.step("GetComboLaps", &[], || drop(api.get_combo_laps("Spa", "Porsche 963", "AMS2")));
    t.step("GetTrackCorridor", &[], || drop(api.get_track_corridor(12)));
    t.step("GetSessionLaps", &[], || drop(api.get_session_laps(12)));
    t.step("GetTracksList", &[], || drop(api.get_tracks_list()));
    t.step("GetTrackShape", &[], || drop(api.get_track_shape("Spa", Some("GP"), Some("AMS2"))));
    t.step("GetTrackLeaderboard", &[], || drop(api.get_track_leaderboard("Spa", Some("GP"), Some("Porsche 963"), Some("LMDh"))));
    t.step("GetLiveries", &[], || drop(api.get_liveries(2, 20, Some("AMS2"), false)));
    t.step("GetLiveries mine", &[], || drop(api.get_liveries(1, 10, Some("AMS2"), true)));
    t.step("GetLiveryThumb", &[], || drop(api.get_livery_thumb(5)));
    t.step("DeleteLivery", &[], || assert!(api.delete_livery(5)));
    t.step("GetRatingHistory", &[], || drop(api.get_rating_history()));
    t.step("GetCommunityProfiles", &[], || drop(api.get_community_profiles()));
    t.step("GetCommunityUserProfile", &[], || drop(api.get_community_user_profile(9)));
    t.step("GetCommunityUserSessions", &[], || drop(api.get_community_user_sessions(9)));
    t.step("GetCommunitySessionReport", &[], || drop(api.get_community_session_report(9, 12)));
    t.step("GetCommunityLapTrace", &[], || drop(api.get_community_lap_trace(9, 12, "best")));
    t.step("GetRealRaces", &[], || drop(api.get_real_races("f1", 2026, None)));
    t.step("GetRealRaceReport", &[], || drop(api.get_real_race_report("2026/5", Some("nl"), None)));
    t.step("GetRealRaceReport plain", &[], || drop(api.get_real_race_report("x", None, None)));

    // ── Benchmarks ──
    t.step("GetTrackBenchmark", &[], || drop(api.get_track_benchmark("Spa", "Porsche 963", "AMS2")));
    t.step("GetCornerBenchmarks", &[], || drop(api.get_corner_benchmarks("Spa", "Porsche 963", "")));
    t.step("GetSetupBenchmark", &[], || drop(api.get_setup_benchmark("Spa", "Porsche 963", "AMS2", "wet")));
    t.step("GetPlayerPercentile", &[], || drop(api.get_player_percentile("Spa", "Porsche 963", 83.457, "AMS2")));

    // ── Voice chat ──
    t.step("GetIceConfig", &[], || drop(api.get_ice_config()));
    t.step("UnlockVoiceChannel", &[], || assert_eq!(api.unlock_voice_channel(3, "s3cret"), RoomAccess::Granted));
    t.step("JoinTeamRoom", &[(200, r#"{"channel_id":8,"name":"Team Rood"}"#)], || {
        let room = api.join_team_room("Team Rood", "s3cret");
        assert_eq!((room.access, room.channel_id, room.kind.as_deref()), (RoomAccess::Granted, Some(8), Some("team")));
    });
    t.step("GetPublicRoom", &[(200, r#"{"channel_id":1,"name":"Lobby","kind":"lobby"}"#)], || {
        let room = api.get_public_room();
        assert_eq!((room.channel_id, room.name.as_deref(), room.kind.as_deref()), (Some(1), Some("Lobby"), Some("lobby")));
    });
    t.step("CreateVoiceChannel", &[(200, r#"{"channel_id":9}"#)], || assert_eq!(api.create_voice_channel("Kanaal", None), (Some(9), None)));
    t.step("CreateVoiceChannel password", &[(200, r#"{"channel_id":10}"#)], || {
        assert_eq!(api.create_voice_channel("Kanaal", Some("pw")), (Some(10), None));
    });
    t.step("GetVoiceChannels", &[], || drop(api.get_voice_channels()));
    t.step("UpdateRacePresence", &[], || drop(api.update_race_presence("Ann", "Spa", "Race", &["Ann", "Bob"], None)));
    t.step("UpdateRacePresence lobby", &[], || drop(api.update_race_presence("Ann", "Spa", "Race", &["Ann", "Bob"], Some("lobby-1"))));
    t.step("ClearRacePresence", &[], || api.clear_race_presence());
    t.step("GetAudioSettings", &[], || drop(api.get_audio_settings()));
    t.step("SaveAudioSettings", &[], || {
        assert!(api.save_audio_settings(&AudioSettings { mic_gain: 1.5, device: None, noise_gate: true }));
    });

    // ── Coaching translations ──
    t.step("GetAvailableLanguages", &[], || drop(api.get_available_languages()));
    t.step("GetLanguagePackInfo", &[], || drop(api.get_language_pack_info("nl")));
    t.step("GetTranslations", &[], || drop(api.get_translations("nl")));
    t.step("SyncResponses since", &[], || drop(api.sync_responses("nl", Some(1_700_000_000))));
    t.step("SyncResponses", &[], || drop(api.sync_responses("pt-br", None)));
    t.step("SubmitResponses", &[], || assert!(api.submit_responses(&[("jack", "brake_late", "nl", "Rem later, één keer")])));
    t.step("DownloadAudioPack", &[(404, r#"{"error":"none"}"#)], || {
        assert!(!api.download_audio_pack("nl", &scratch.join("audio"), None, None));
    });

    // ── Community and messaging ──
    t.step("GetOnlineUsers", &[], || assert_eq!(api.get_online_users(), Some(Vec::new())));
    t.step("GetConversations", &[], || assert_eq!(api.get_conversations(), Some(Vec::new())));
    t.step("CreateConversation", &[], || drop(api.create_conversation(9)));
    t.step("GetMessages", &[], || drop(api.get_messages(4)));
    t.step("SendMessage", &[], || assert!(api.send_message(4, "hoi")));
    t.step("MarkConversationRead", &[], || api.mark_conversation_read(4));
    t.step("GetRelationships", &[], || drop(api.get_relationships()));
    t.step("AddRelationship", &[], || assert!(api.add_relationship(9, "friend")));
    t.step("RemoveRelationship", &[], || assert!(api.remove_relationship(9)));

    // ── Leaderboards ──
    t.step("GetLeaderboardXp", &[], || drop(api.get_leaderboard_xp()));
    t.step("GetLeaderboardSafety", &[], || drop(api.get_leaderboard_safety()));
    t.step("GetOtherPlayersBestLap", &[], || assert_eq!(api.get_other_players_best_lap("Spa", "Porsche 963"), None));

    // ── Quiz ──
    t.step("GetQuizCountries", &[], || drop(api.get_quiz_countries()));
    t.step("GetQuizCategories", &[], || drop(api.get_quiz_categories("NL")));
    t.step("StartQuiz", &[], || drop(api.start_quiz("NL", Some("Voorrang"), Some("nl"))));
    t.step("StartQuiz plain", &[], || drop(api.start_quiz("NL", None, None)));
    t.step("GetQuizQuestion", &[], || drop(api.get_quiz_question(77, Some("nl"))));
    t.step("AnswerQuiz", &[], || drop(api.answer_quiz(5, 77, "B")));
    t.step("CompleteQuiz", &[], || drop(api.complete_quiz(5)));
    t.step("GetQuizStats", &[], || drop(api.get_quiz_stats()));
    t.step("GetQuizLeaderboard", &[], || drop(api.get_quiz_leaderboard()));
    t.step("ReportQuizQuestion", &[], || drop(api.report_quiz_question(77, "wrong", "fout antwoord", Some("nl"))));
    t.step("ReportQuizQuestion plain", &[], || drop(api.report_quiz_question(77, "wrong", "x", None)));

    // ── Setup capabilities ──
    let car = SetupCapabilityCar { game: "AMS2".into(), car: "Porsche 963".into(), car_class: "LMDh".into() };
    t.step("SetupCapabilities read", &[], || {
        assert_eq!(api.setup_capabilities(&url, "tok-cap", &car, None, None), Some(SetupCapabilityResponse::default()));
    });
    t.step("SetupCapabilities edit", &[], || {
        let edit = SetupCapabilityEdit { parameter: SetupParam::RearWing, axle: Axle::Rear, state: SetupCapabilityState::Fixed };
        drop(api.setup_capabilities(&url, "tok-cap", &car, Some(&edit), None));
    });

    // ── The player's own data, and the end of the account ──
    let export = concat!(
        r#"{"rijden":{"sessies":[{"id":12,"telemetrie":{"csv":"/api/profile/export/sessions/12/telemetry.csv"}},"#,
        r#"{"id":13,"telemetrie":{"csv":"https://elsewhere.example/x.csv"}}]}}"#
    );
    t.step("ExportMyData", &[(200, export), (200, "a,b\n1,2\n")], || {
        let result = api.export_my_data(&scratch.join("export"), None, None).unwrap();
        assert!(result.success, "{:?}", result.error);
        assert_eq!(result.sessions, 1, "only the server's own export paths are followed");
        assert_eq!(std::fs::read_to_string(scratch.join("export").join("sessie-12-telemetrie.csv")).unwrap(), "a,b\n1,2\n");
    });
    t.step("DeleteAccount", &[(200, r#"{"completed":true}"#)], || {
        let result = api.delete_account("pw-1");
        assert!(result.success && result.completed);
    });

    // ── Friends and teams ──
    let social_url = format!("{url}/");
    let social = SocialClient::new(move || social_url.clone(), || Some("tok-social".to_string()));
    let social = &social;
    t.step("Social.FindPlayers", &[], || assert_eq!(social.find_players("an n"), Some(Vec::new())));
    t.step("Social.Friends", &[], || drop(social.friends()));
    t.step("Social.FriendRequests", &[], || drop(social.friend_requests()));
    t.step("Social.AskFriend", &[], || assert_eq!(social.ask_friend(9).as_deref(), Some("")));
    t.step("Social.AcceptFriend", &[], || assert!(social.accept_friend(31)));
    t.step("Social.DropFriendRequest", &[], || assert!(social.drop_friend_request(31)));
    t.step("Social.RemoveFriend", &[], || assert!(social.remove_friend(9)));
    t.step("Social.MyTeams", &[], || drop(social.my_teams()));
    t.step("Social.FindTeams", &[], || drop(social.find_teams("rood & wit")));
    t.step("Social.TeamMembers", &[], || assert_eq!(social.team_members(6), None));
    t.step("Social.CreateTeam", &[], || assert_eq!(social.create_team("Team Rood", "Snel \"en\" eerlijk"), ""));
    t.step("Social.Invite", &[], || assert!(social.invite(6, 9)));
    t.step("Social.AskToJoin", &[], || assert!(social.ask_to_join(6)));
    t.step("Social.JoinTeam", &[], || drop(social.join_team(6)));
    t.step("Social.AcceptTeam", &[], || assert!(social.accept_team(15)));
    t.step("Social.DropTeamInvite", &[], || assert!(social.drop_team_invite(15)));
    t.step("Social.Leave", &[], || assert!(social.leave(6)));
    t.step("Social.RemoveMember", &[], || assert!(social.remove_member(6, 9)));
    t.step("Social.DeleteTeam", &[], || assert!(social.delete_team(6)));
    t.step("Social.Player", &[], || assert_eq!(social.player(9), None));
    t.step("Social.MyPrivacy", &[], || assert_eq!(social.my_privacy(), None));
    t.step("Social.SetMyPrivacy", &[], || assert!(social.set_my_privacy(&[("stats", true), ("teams", false)])));
    t.step("Social.TeamVoice", &[], || assert_eq!(social.team_voice(6), Some((0, String::new()))));

    let _ = std::fs::remove_dir_all(&scratch);

    // Request for request what the C# client sent
    let golden: Vec<&str> = include_str!("testdata/golden_requests.txt").lines().collect();
    let mut differences = Vec::new();
    for (at, line) in tour.lines.iter().enumerate() {
        match golden.get(at) {
            Some(expected) if expected == line => {}
            Some(expected) => differences.push(format!("line {}:\n  C#:   {expected}\n  Rust: {line}", at + 1)),
            None => differences.push(format!("line {}: not in the golden file\n  Rust: {line}", at + 1)),
        }
    }
    assert!(differences.is_empty(), "{} of {} lines differ\n{}", differences.len(), tour.lines.len(), differences.join("\n"));
    assert_eq!(tour.lines.len(), golden.len(), "the golden file has more lines than the tour sent");
    assert_eq!(golden.iter().filter(|l| l.starts_with("# ")).count(), 150);
    assert_eq!(golden.iter().filter(|l| !l.starts_with("# ")).count(), 154);
}
