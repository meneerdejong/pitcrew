use super::*;
use crate::profile_sync::test_server::TestServer;
fn setup() -> (tempfile::TempDir, Config, TestServer) {
    let temp = tempfile::tempdir().unwrap();
    let server = TestServer::start();
    let mut cfg = Config::load(&AiChatService::new());
    cfg.provider = "customapi".into();
    cfg.preset = "openai".into();
    cfg.endpoint = server.url();
    cfg.custom_key = "loopback-fixture".into();
    cfg.custom[1] = "crew".into();
    (temp, cfg, server)
}
#[test]
fn own_server_discovers_voices_uses_saved_profile_cache_and_throttles_failed_requests() {
    let (dir, cfg, server) = setup();
    let p = Provider::new(cfg, dir.path()).unwrap();
    let cancel = AtomicBool::new(false);
    server.push(200, r#"{"voices":[{"id":"crew"},"captain","crew"]}"#);
    assert_eq!(
        p.voices(&cancel).unwrap(),
        [
            ("captain".into(), "captain".into()),
            ("crew".into(), "crew".into())
        ]
    );
    let req = server.take();
    assert_eq!(req[0].target, "/v1/audio/voices");
    assert_eq!(
        req[0].header("authorization"),
        Some("Bearer loopback-fixture")
    );
    let wav = cloud_audio::pcm(22050, [-1250, 1250]).unwrap();
    server.push_with(200, &[("Content-Type", "audio/wav")], &wav);
    assert_eq!(p.render("hello", "Jack", 1.3, &cancel).unwrap(), wav);
    let req = server.take();
    assert_eq!(req.len(), 1);
    assert_eq!(req[0].target, "/v1/audio/speech");
    let body: Value = serde_json::from_slice(&req[0].body).unwrap();
    assert_eq!(body["voice"], "crew");
    assert_eq!(body["input"], "hello");
    assert_eq!(p.render("hello", "Jack", 1.3, &cancel).unwrap(), wav);
    assert!(server.take().is_empty());
    server.push(503, "offline");
    assert!(p.render("another", "Fred", 1., &cancel).is_err());
    assert_eq!(server.take().len(), 1);
    assert!(p.render("fallback", "Jack", 1., &cancel).is_err());
    assert!(server.take().is_empty());
    assert_eq!(
        fs::read_dir(dir.path().join("CloudVoiceCache"))
            .unwrap()
            .count(),
        1
    );
}
#[test]
fn elevenlabs_uses_coach_voice_or_borrowed_voice_and_multilingual_pcm() {
    let (dir, mut cfg, server) = setup();
    cfg.provider = "elevenlabs".into();
    cfg.eleven_key = "fixture".into();
    cfg.eleven[1] = "crew/a".into();
    let p = Provider::at(cfg, dir.path(), Url::parse(&server.url()).unwrap()).unwrap();
    let cancel = AtomicBool::new(false);
    server.push(
        200,
        r#"{"voices":[{"voice_id":"crew/a","name":"Example","category":"own"}]}"#,
    );
    assert_eq!(
        p.voices(&cancel).unwrap()[0],
        ("crew/a".into(), "Example (own)".into())
    );
    server.take();
    server.push_with(200, &[("Content-Type", "audio/pcm")], &[10, 0, 20, 0]);
    let wav = p.render("test", "Fred", 2., &cancel).unwrap();
    let mut wav = hound::WavReader::new(std::io::Cursor::new(wav)).unwrap();
    assert_eq!(wav.spec().sample_rate, 24000);
    assert_eq!(
        wav.samples::<i16>().collect::<Result<Vec<_>, _>>().unwrap(),
        [10, 20]
    );
    let req = server.take();
    assert_eq!(
        req[0].target,
        "/v1/text-to-speech/crew%2Fa?output_format=pcm_24000"
    );
    assert_eq!(req[0].header("xi-api-key"), Some("fixture"));
    let body: Value = serde_json::from_slice(&req[0].body).unwrap();
    assert_eq!(body["model_id"], "eleven_multilingual_v2");
    assert!((body["voice_settings"]["speed"].as_f64().unwrap() - 1.2).abs() < 0.0001);
    p.cancel();
    assert!(p.render("new", "Jack", 1., &cancel).is_err());
    assert!(server.take().is_empty());
}
#[test]
fn manual_provider_accepts_streaming_wav_json_samples_base64_and_mp3() {
    let (dir, mut cfg, server) = setup();
    cfg.preset = "custom".into();
    let p = Provider::new(cfg, dir.path()).unwrap();
    let cancel = AtomicBool::new(false);
    let mut wav = cloud_audio::pcm(22050, [-123, 456]).unwrap();
    let length = wav.len();
    wav[4..8].copy_from_slice(&u32::MAX.to_le_bytes());
    wav[length - 8..length - 4].copy_from_slice(&u32::MAX.to_le_bytes());
    server.push_with(
        200,
        &[("Content-Type", "application/json")],
        &serde_json::to_vec(&json!({"audio":STANDARD.encode(&wav)})).unwrap(),
    );
    let a = p.synth("a", "Carlo", 1., &cancel, false).unwrap();
    assert_eq!(
        hound::WavReader::new(std::io::Cursor::new(a))
            .unwrap()
            .duration(),
        2
    );
    server.push_with(
        200,
        &[("Content-Type", "application/json")],
        br#"{"output":[-1,0,1]}"#,
    );
    let a = p.synth("b", "Carlo", 1., &cancel, false).unwrap();
    assert_eq!(
        hound::WavReader::new(std::io::Cursor::new(a))
            .unwrap()
            .duration(),
        3
    );
    server.push_with(
        200,
        &[("Content-Type", "audio/mpeg")],
        include_bytes!("sample.mp3"),
    );
    let a = p.synth("c", "Carlo", 1., &cancel, false).unwrap();
    let mut reader = hound::WavReader::new(std::io::Cursor::new(a)).unwrap();
    assert!(reader
        .samples::<i16>()
        .any(|v| v.unwrap().unsigned_abs() > 50));
    let req = server.take();
    assert_eq!(req.len(), 3);
    assert_eq!(
        serde_json::from_slice::<Value>(&req[0].body).unwrap()["text"],
        "a"
    );
}
#[test]
fn cancellation_interrupts_an_unresponsive_provider_without_waiting_for_its_timeout() {
    use std::{io::Read, net::TcpListener, thread, time::Instant};
    let (dir, mut cfg, _) = setup();
    let sock = TcpListener::bind("127.0.0.1:0").unwrap();
    cfg.endpoint = format!("http://{}", sock.local_addr().unwrap());
    let (sent, started) = std::sync::mpsc::channel();
    let (release, done) = std::sync::mpsc::channel();
    let server = thread::spawn(move || {
        let (mut s, _) = sock.accept().unwrap();
        s.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
        let mut buf = [0; 512];
        let _ = s.read(&mut buf);
        sent.send(()).unwrap();
        let _ = done.recv_timeout(Duration::from_secs(4));
    });
    let p = Provider::new(cfg, dir.path()).unwrap();
    let cancel = Arc::new(AtomicBool::new(false));
    let flag = cancel.clone();
    let request = thread::spawn(move || p.render("test", "Fred", 1., &flag));
    started.recv_timeout(Duration::from_secs(3)).unwrap();
    let start = Instant::now();
    cancel.store(true, Ordering::Release);
    assert!(request.join().unwrap().is_err());
    assert!(start.elapsed() < Duration::from_secs(1));
    release.send(()).unwrap();
    server.join().unwrap();
}

#[test]
fn connection_checks_current_settings_and_http_media_without_playback_or_caching() {
    crate::resources::initialize_tool_language("en");
    let (dir, mut config, server) = setup();
    config.model = "current-model".into();
    config.endpoint.push_str("/v1");
    let provider = Provider::new(config, dir.path()).unwrap();
    let cancel = AtomicBool::new(false);
    server.push_with(
        200,
        &[("Content-Type", "audio/mpeg; charset=binary")],
        b"not a sound",
    );
    let status = provider.test_connection(&cancel).unwrap();
    assert!(status.contains("200 OK") && status.contains("audio/mpeg"));
    assert!(!status.contains("binary"));
    let req = server.take();
    assert_eq!(req.len(), 1);
    assert_eq!(req[0].target, "/v1/audio/speech");
    let json: Value = serde_json::from_slice(&req[0].body).unwrap();
    assert_eq!(json["input"], "Test.");
    assert_eq!(json["voice"], "crew");
    assert_eq!(json["model"], "current-model");
    assert!(!dir.path().join("CloudVoiceCache").exists());
    server.push(
        401,
        &format!("access denied loopback-fixture {}", "z".repeat(500)),
    );
    let reason = provider.test_connection(&cancel).unwrap_err();
    assert!(reason.contains("401") && reason.contains("access denied"));
    assert!(!reason.contains("loopback-fixture"));
    assert!(!reason.contains(&"z".repeat(151)));
}

#[test]
fn presets_supply_defaults_and_ignore_unsupported_voice_directories() {
    let (dir, mut cfg, server) = setup();
    cfg.preset = "huggingface".into();
    cfg.preset_changed();
    assert_eq!(cfg.endpoint, HF_BASE);
    cfg.model = " demo/voice ".into();
    assert_eq!(
        cfg.custom_url().unwrap().as_str(),
        format!("{HF_BASE}demo/voice")
    );
    cfg.preset = "openai".into();
    cfg.preset_changed();
    assert_eq!(cfg.endpoint, "http://localhost:8000");
    cfg.endpoint = format!("{}/custom/v1/audio/speech", server.url());
    cfg.preset_changed();
    assert_eq!(cfg.custom_url().unwrap().as_str(), cfg.endpoint);
    assert_eq!(
        cfg.discovery_url(&eleven_base()).unwrap().path(),
        "/custom/v1/audio/voices"
    );
    for path in ["/speech?x=1", "/speech#part"] {
        cfg.endpoint = format!("{}{path}", server.url());
        let provider = Provider::new(cfg.clone(), dir.path()).unwrap();
        assert!(provider.voices(&AtomicBool::new(false)).unwrap().is_empty());
    }
    cfg.preset = "custom".into();
    cfg.model = "trainer/Jack v2".into();
    cfg.endpoint = format!("{}/custom/{{model}}/", server.url());
    assert_eq!(
        cfg.custom_url().unwrap().path(),
        "/custom/trainer%2FJack%20v2/"
    );
    cfg.provider = "elevenlabs".into();
    cfg.eleven_key.clear();
    let provider = Provider::at(cfg, dir.path(), Url::parse(&server.url()).unwrap()).unwrap();
    let flag = AtomicBool::new(false);
    assert!(provider.voices(&flag).unwrap().is_empty());
    assert!(provider.test_connection(&flag).is_err());
    assert!(server.take().is_empty());
}
