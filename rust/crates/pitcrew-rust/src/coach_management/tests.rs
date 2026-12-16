use super::*;
use crate::profile_sync::test_server::TestServer;
use pitcrew_core::championship::DotNetRandom;
use pitcrew_services::{analysis::NightProposal, api::zip::ZipWriter};
use std::fs;

pub(super) fn setup() -> (tempfile::TempDir, LocalTelemetryStore, ResponseManager) {
    let temp = tempfile::tempdir().unwrap();
    let store = LocalTelemetryStore::new();
    assert!(store.initialize(Some(temp.path().join("Data").to_str().unwrap())));
    let r = ResponseManager::new(DotNetRandom::new(73));
    r.load_built_in(r#"{"en":{"Jack":{"fuel":["Pit now","Fuel {0}"],"rain":["Rain"]},"Carlo":{"fuel":["Box"]}},"nl":{"Jack":{"fuel":["Ga nu","Brandstof {0}"]}}}"#).unwrap();
    (temp, store, r)
}
fn proposal() -> NightProposal {
    NightProposal {
        id: "2026-01-test".into(),
        coach: "Jack".into(),
        lang: "en".into(),
        trigger: "fuel".into(),
        current: "Pit now".into(),
        proposed: "Box this lap".into(),
        ..Default::default()
    }
}
#[test]
fn texts_validate_before_writing_and_load_by_profile() {
    let (_profile, s, r) = setup();
    let (_other, s2, _) = setup();
    assert!(data::set(&s, &r, "Jack", "en", "fuel", "  Box soon \n Fuel {0} ").unwrap());
    assert!(data::set(&s, &r, "Jack", "nl", "fuel", "  Kom binnen ").unwrap());
    assert!(!data::set(&s, &r, "Jack", "en", "fuel", "Fuel {9}").unwrap());
    assert_eq!(
        r.user_texts("en", "Jack", "fuel").unwrap(),
        ["Box soon", "Fuel {0}"]
    );
    data::load(&s2, &r);
    assert_eq!(r.user_texts("en", "Jack", "fuel"), None);
    data::load(&s, &r);
    assert_eq!(r.user_texts("nl", "Jack", "fuel").unwrap(), ["Kom binnen"]);
    assert!(data::set(&s, &r, "Jack", "en", "fuel", "").unwrap());
    data::load(&s2, &r);
    data::load(&s, &r);
    assert_eq!(r.user_texts("en", "Jack", "fuel"), Some(vec![]));
    assert!(data::effective(&r, "Jack", "en", "fuel").is_empty());
    assert!(data::set(&s, &r, "Jack", "en", "fuel", "Pit now\nFuel {0}").unwrap());
    assert_eq!(r.user_texts("en", "Jack", "fuel"), None);
    assert_eq!(r.user_texts("nl", "Jack", "fuel").unwrap(), ["Kom binnen"]);
    s.save_coach_setting("jack_coach_texts", "broken").unwrap();
    assert!(data::set(&s, &r, "Jack", "nl", "fuel", "fixed").is_err());
    assert_eq!(
        s.get_coach_setting("jack_coach_texts").unwrap().as_deref(),
        Some("broken")
    );
}
#[test]
fn night_acceptance_undo_and_owned_export_survive_a_restart() {
    let (dir, s, r) = setup();
    let p = proposal();
    assert_eq!(
        data::decide(&s, &r, &p, data::Action::Leave).unwrap(),
        "left"
    );
    assert_eq!(
        data::decide(&s, &r, &p, data::Action::Take).unwrap(),
        "taken"
    );
    assert_eq!(
        data::decide(&s, &r, &p, data::Action::Leave).unwrap(),
        "taken"
    );
    data::load(&s, &r);
    assert_eq!(
        r.user_texts("en", "Jack", "fuel").unwrap(),
        ["Box this lap", "Fuel {0}"]
    );
    night::export(dir.path(), &s).unwrap();
    let path = dir
        .path()
        .join("Night/proposals/decisions")
        .join(format!("{}.json", night::id(&s)));
    let json: serde_json::Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
    assert_eq!(json[&p.id]["status"], "taken");
    assert!(data::set(&s, &r, "Jack", "en", "fuel", "Manually changed").unwrap());
    assert_eq!(
        data::decide(&s, &r, &p, data::Action::Undo).unwrap(),
        "gone"
    );
    assert!(data::set(&s, &r, "Jack", "en", "fuel", "Box this lap\nFuel {0}").unwrap());
    assert_eq!(
        data::decide(&s, &r, &p, data::Action::Undo).unwrap(),
        "undone"
    );
    assert!(r.user_texts("en", "Jack", "fuel").is_none());
    fs::write(&path, "someone else's changes").unwrap();
    assert!(night::export(dir.path(), &s).is_err());
    assert_eq!(fs::read_to_string(path).unwrap(), "someone else's changes");
    assert_eq!(
        s.get_coach_setting(data::DIRTY).unwrap().as_deref(),
        Some("1")
    );
}
#[test]
fn proposal_source_and_user_choice_export_stay_separate() {
    let (dir, s, r) = setup();
    let official = tempfile::tempdir().unwrap();
    fs::create_dir(official.path().join("proposals")).unwrap();
    let fixture =
        br#"{"debrief":"Practice","points":[],"proposals":[],"observations":["Running wide"]}"#;
    let input = official.path().join("proposals/2026-11-12.json");
    fs::write(&input, fixture).unwrap();
    let (_, before) = night::read_from(dir.path(), official.path());
    assert_eq!(before.first().unwrap().debrief, "Practice");
    data::decide(&s, &r, &proposal(), data::Action::Take).unwrap();
    night::export(dir.path(), &s).unwrap();
    assert_eq!(night::read_from(dir.path(), official.path()).1, before);
    assert_eq!(fs::read(&input).unwrap(), fixture);
    assert!(!official.path().join("proposals/decisions").exists());
}
#[test]
fn loopback_pack_installs_exact_audio_offline_and_cancellation_preserves_current_version() {
    let (dir, s, r) = setup();
    let server = TestServer::start();
    let api = PitCrewApiClient::new();
    api.set_base_url(&server.url());
    let payload = r#"{"version":4,"translations":[{"coach":"Jack","trigger_type":"fuel","variant_index":0,"response_text":"Ga nu","is_static":1,"has_audio":1}]}"#;
    server.push(200, payload);
    let mut zip = ZipWriter::new(Vec::new());
    zip.add("Jack_fuel_0.wav", b"WAV fixture", false).unwrap();
    server.push_with(200, &[], &zip.finish().unwrap());
    assert!(packs::install(
        dir.path(),
        &s,
        "nl",
        &api,
        &AtomicBool::new(false),
        &mut |_, _| {}
    )
    .unwrap());
    let path = packs::recording(dir.path(), &s, "nl", "Jack", "fuel", "Ga nu").unwrap();
    assert_eq!(fs::read(&path).unwrap(), b"WAV fixture");
    assert!(packs::recording(dir.path(), &s, "nl", "Jack", "fuel", "Anders").is_none());
    r.set_language("nl");
    let active = packs::active(dir.path(), &s, &r);
    assert_eq!(
        active.lock().unwrap().get_audio_path("Jack", "fuel", 0),
        Some(path.as_path())
    );
    assert_eq!(server.take().len(), 2);
    assert!(!packs::install(
        dir.path(),
        &s,
        "nl",
        &api,
        &AtomicBool::new(true),
        &mut |_, _| {}
    )
    .unwrap());
    assert!(server.take().is_empty());
    assert_eq!(s.get_language_pack_version("nl").unwrap(), 4);
    let cancel = AtomicBool::new(false);
    server.push(200, payload);
    assert!(
        !packs::install(dir.path(), &s, "nl", &api, &cancel, &mut |pct, _| {
            if pct >= 20 {
                cancel.store(true, Ordering::Release)
            }
        })
        .unwrap()
    );
    assert_eq!(s.get_language_pack_version("nl").unwrap(), 4);
    assert!(path.exists());
    packs::delete(dir.path(), &s, "nl").unwrap();
    packs::refresh(&active, dir.path(), &s, &r);
    assert!(active
        .lock()
        .unwrap()
        .get_audio_path("Jack", "fuel", 0)
        .is_none());
    assert_eq!(
        r.get_all_responses("Jack", "fuel"),
        ["Ga nu", "Brandstof {0}"]
    );
}
#[test]
fn review_previews_once_and_retries_only_the_acknowledged_contents() {
    let (dir, s, r) = setup();
    let server = TestServer::start();
    let api = PitCrewApiClient::new();
    api.set_base_url(&server.url());
    let cancel = AtomicBool::new(false);
    assert!(data::set(&s, &r, "Jack", "en", "fuel", "Pit now\nMy line").unwrap());
    let batch = review::prepare(dir.path(), &s, &r).unwrap().unwrap();
    assert_eq!(batch.lines.len(), 1);
    assert!(server.take().is_empty());
    server.push(200, r#"{"protocol":"coach-review-idempotent-v1"}"#);
    server.push(503, "{}");
    assert!(review::submit(dir.path(), &batch.id, &api, &cancel).is_err());
    let sent = server.take();
    assert_eq!(sent.len(), 2);
    assert!(!review::discard(dir.path(), &batch.id).unwrap());
    assert!(data::set(&s, &r, "Jack", "en", "fuel", "Another line").unwrap());
    let retry = review::prepare(dir.path(), &s, &r).unwrap().unwrap();
    assert_eq!(retry.id, batch.id);
    server.push(
        200,
        &serde_json::json!({"success":true,"request_id":batch.id,"submitted":1}).to_string(),
    );
    assert_eq!(
        review::submit(dir.path(), &retry.id, &api, &cancel).unwrap(),
        1
    );
    let retried = server.take();
    assert_eq!(retried.len(), 1);
    assert_eq!(retried[0].text(), sent[1].text());
    let next = review::prepare(dir.path(), &s, &r).unwrap().unwrap();
    assert_ne!(next.id, batch.id);
    assert_eq!(next.lines[0].response_text, "Another line");
}

#[test]
fn published_lines_refresh_once_offline_and_do_not_upload_or_overwrite_personal_edits() {
    let (dir, store, r) = setup();
    let mut m = Management::new(dir.path().into(), &store, &r);
    let server = TestServer::start();
    let api = Arc::new(PitCrewApiClient::new());
    api.set_base_url(&server.url());
    m.refresh_lines(dir.path(), &r, &api);
    assert!(!m.updates.busy());
    server.push(200, r#"{"user_id":42,"username":"driver","token":"test-only"}"#);
    assert!(api.login("driver","test",None).success);
    server.take();
    assert!(data::set(&store, &r, "Jack", "en", "fuel", "My own message").unwrap());
    let finish=|m:&mut Management| {
        for _ in 0..250 {
            m.refresh_lines(dir.path(),&r,&api);
            if !m.updates.busy(){return;}
            std::thread::sleep(Duration::from_millis(10));
        }
        panic!("no response");
    };
    server.push(200,r#"{"responses":[{"coach":"Jack","trigger_type":"fuel","variant_index":1,"response_text":"Later","updated_unix":4},{"coach":"Jack","trigger_type":"fuel","variant_index":0,"response_text":"First","updated_unix":1}]}"#);
    finish(&mut m);
    m.refresh_lines(dir.path(),&r,&api);
    let calls=server.take();
    assert_eq!(calls.len(),1);
    assert_eq!(calls[0].method,"GET");
    assert_eq!(calls[0].target,"/api/coaching/responses/sync?lang=en&since=0");
    assert_eq!(data::effective(&r,"Jack","en","fuel"),["My own message"]);
    assert_eq!(data::defaults(&r,"Jack","en","fuel"),["First","Later"]);
    server.push(200,r#"{"responses":[{"coach":"Jack","trigger_type":"fuel","variant_index":0,"response_text":"Legacy"}]}"#);
    m.request_updates(&r,&api,"en".into(),true);
    finish(&mut m);
    let (_,_,fresh)=setup();
    updates::load(dir.path(),&fresh);
    assert_eq!(data::effective(&fresh,"Jack","en","fuel"),["First","Later"]);
    assert_eq!(data::effective(&fresh,"Jack","nl","fuel"),["Ga nu","Brandstof {0}"]);
    server.push(200,r#"{"responses":[]}"#);
    m.request_updates(&r,&api,"en".into(),true);
    finish(&mut m);
    assert_eq!(data::defaults(&r,"Jack","en","fuel"),["Pit now","Fuel {0}"]);
}

#[test]
fn night_badge_and_fold_follow_decisions_and_undo_across_both_sources() {
    let (dir, store, responses) = setup();
    let official = tempfile::tempdir().unwrap();
    let incoming = official.path().join("proposals");
    let own = dir.path().join("Night/proposals");
    for folder in [&incoming, &own] {
        fs::create_dir_all(folder).unwrap();
    }
    let file = |debrief: &str| {
        serde_json::json!({
            "debrief":debrief, "tekstvoorstellen":[{
                "coach":"Jack", "taal":"en", "trigger":"fuel", "huidige_tekst":"Pit now",
                "voorstel":"Box this lap", "waarom":"More precise"
            }]
        })
        .to_string()
    };
    fs::write(incoming.join("2026-11-12.json"), file("Older night")).unwrap();
    fs::write(incoming.join("2026-11-13.json"), file("Duplicate date")).unwrap();
    fs::write(own.join("2026-11-13.json"), file("Latest night")).unwrap();
    let mut m = Management::new(dir.path().into(), &store, &responses);
    m.nights = Some(night::read_from(dir.path(), official.path()));
    let sets = m.nights.as_ref().unwrap().1.clone();
    assert_eq!(sets.len(), 2);
    assert_eq!(sets[0].debrief, "Latest night");
    assert_eq!(sets[1].debrief, "Older night");
    let badge = |n: i32| L::get_args("x.night_proposals_count", &[n.into()]);
    let fold = |n: i32| L::get_args("ui.coach.proposals_fold", &[1.into(), n.into()]);
    // A previous decision outside the displayed nights must not cancel an open proposal.
    data::decide(&store, &responses, &proposal(), data::Action::Leave).unwrap();
    m.choices = data::decisions(&store).unwrap();
    assert_eq!(m.proposals_label(), badge(2));
    assert_eq!(night::fold(&sets[1], &m.choices), fold(1));
    m.apply_proposal(&store, &responses, &sets[0].texts[0], data::Action::Leave);
    assert_eq!(m.proposals_label(), badge(1));
    m.apply_proposal(&store, &responses, &sets[1].texts[0], data::Action::Take);
    assert_eq!(m.proposals_label(), L::get("x.night_proposals"));
    assert_eq!(night::fold(&sets[1], &m.choices), fold(0));
    m.apply_proposal(&store, &responses, &sets[1].texts[0], data::Action::Undo);
    assert_eq!(m.proposals_label(), badge(1));
    assert_eq!(night::fold(&sets[1], &m.choices), fold(1));
    assert!(!incoming.join("decisions").exists());
    assert_eq!(night::read_from(dir.path(), official.path()).1, sets);
}

#[test]
fn proposals_render_latest_reason_and_an_older_folded_summary() {
    let (dir, store, responses) = setup();
    let mut m = Management::new(dir.path().into(), &store, &responses);
    let mut p = proposal();
    p.why = "Because".into();
    p.trigger = "cc_fuel_low_jack".into();
    let latest = NightProposalSet {
        date: "2026-11-13".into(),
        debrief: "Latest debrief".into(),
        texts: vec![p],
        ..Default::default()
    };
    let older = NightProposalSet {
        date: "2026-11-12".into(),
        debrief: "Older debrief".into(),
        texts: vec![proposal()],
        ..Default::default()
    };
    let summary = night::fold(&older, &m.choices);
    m.nights = Some((dir.path().into(), vec![latest, older]));
    let ctx = egui::Context::default();
    let mut text = String::new();
    for _ in 0..3 {
        let output = ctx.run(Default::default(), |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| m.proposals(ui, &store, &responses, None));
        });
        text.clear();
        for shape in output.shapes {
            if let egui::Shape::Text(t) = shape.shape {
                text.push_str(t.galley.text());
            }
        }
    }
    for required in [
        "Latest debrief",
        "Fuel low (EN)",
        "Because",
        &L::get("ui.coach.proposal_why"),
        &summary,
    ] {
        assert!(text.contains(required), "missing {required} in {text}");
    }
    assert!(!text.contains("Older debrief"));
}
