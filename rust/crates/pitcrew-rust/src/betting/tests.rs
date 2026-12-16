use super::*;
use crate::profile_sync::test_server::TestServer;
use serde_json::json;
use std::cell::Cell;
use std::time::Instant;

fn api(s: &TestServer) -> Api {
    let a = PitCrewApiClient::new();
    a.set_base_url(&s.url());
    s.push(
        200,
        r#"{"user_id":42,"username":"driver","token":"local-test"}"#,
    );
    assert!(a.login("driver", "pw", None).success);
    s.take();
    Arc::new(a)
}
fn pick() -> Pick {
    Pick {
        book: Book { id: 7, title: true },
        driver: "ai".into(),
        name: "Racer".into(),
        market: "win",
        odds: 3.0,
        stake: "2,50".into(),
    }
}
fn wait(view: &mut Betting) {
    let before = Instant::now();
    while view.job.is_some() {
        assert!(before.elapsed() < Duration::from_secs(8));
        view.poll();
        thread::sleep(Duration::from_millis(3));
    }
}
#[test]
fn amount_and_visible_round_filters_match_the_original() {
    for (s, expected) in [
        ("0.01", Some("0.01")),
        (" .9 ", Some("0.90")),
        ("100000,0000", Some("100000.00")),
        ("100000.01", None),
        ("0", None),
        ("-1", None),
        ("1e2", None),
        ("2,1.3", None),
        ("2.001", None),
    ] {
        assert_eq!(stake(s).as_deref(), expected);
    }
    let now = DateTime::try_parse_universal("2026-03-21T12:00:00Z").unwrap();
    let cs = json!({"championships":[
        {"id":7,"external_ref":"a-rb","entrants":2,"rounds_total":4,"rounds_done":1,"priced_at":"2026-03-21T12:00:00Z"},
        {"id":8,"external_ref":"stale","entrants":2,"rounds_total":4,"rounds_done":1,"opened_at":"2026-03-07T12:00:00Z"},
        {"id":9,"external_ref":"finished","entrants":2,"rounds_total":4,"rounds_done":4,"priced_at":"2026-03-21T12:00:00Z"}]});
    let rs = json!({"races":[{"id":11,"external_ref":"a-rb-r2","round_number":2,"entrants":2},
        {"id":12,"external_ref":"a-rb-r1","round_number":1,"entrants":2},{"id":13,"external_ref":"finished-r5","round_number":5,"entrants":2}]});
    let (a, b) = subjects(&cs, &rs, now).unwrap();
    assert_eq!(a.len(), 1);
    assert_eq!(b.len(), 1);
    assert_eq!(int(&b[0], "id"), 11);
}
#[test]
fn uncertain_post_cannot_repeat_until_a_fresh_review_and_never_charges_real_currency() {
    let s = TestServer::start();
    let api = api(&s);
    let root = tempfile::tempdir().unwrap();
    let path = root.path().join("betting-pending");
    let current = Cell::new(0);
    assert!(place(&api, &path, &pick(), || {
        let n = current.get();
        current.set(n + 1);
        n == 0
    })
    .is_err());
    assert!(s.take().is_empty());
    assert!(token(&path).unwrap().is_empty());
    s.push(503, "{}");
    assert!(place(&api, &path, &pick(), || true).is_err());
    let sent = s.take();
    assert_eq!(sent.len(), 1);
    assert_eq!(sent[0].target, "/api/betting/bets");
    assert_eq!(
        serde_json::from_slice::<Value>(&sent[0].body).unwrap(),
        json!({"championship_id":7,"driver_ref":"ai","market":"win","stake":"2.50"})
    );
    let t = token(&path).unwrap();
    assert!(!t.is_empty());
    assert!(place(&api, &path, &pick(), || true).is_err());
    assert!(s.take().is_empty());
    assert!(acknowledge(&path, "a different review").is_err());
    let second = OpenGate::new(&path);
    assert!(acknowledge(&path, &t).is_err());
    drop(second);
    acknowledge(&path, &t).unwrap();
    let mut p = pick();
    p.book.title = false;
    p.market = "podium";
    s.push(
        201,
        r#"{"success":true,"bet_id":31,"potential_payout":"8.50"}"#,
    );
    assert_eq!(place(&api, &path, &p, || true).unwrap(), "8.50");
    assert!(token(&path).unwrap().is_empty());
    assert_eq!(
        serde_json::from_slice::<Value>(&s.take()[0].body).unwrap()["race_id"],
        7
    );
}
struct OpenGate {
    _lock: std::fs::File,
}
impl OpenGate {
    fn new(path: &Path) -> Self {
        let f = std::fs::OpenOptions::new()
            .read(true)
            .write(true)
            .open(path)
            .unwrap();
        f.lock().unwrap();
        Self { _lock: f }
    }
}
#[test]
fn read_tabs_review_wallet_ranking_refund_and_protect_foreign_profiles() {
    let s = TestServer::start();
    let api = api(&s);
    let temp = tempfile::tempdir().unwrap();
    let folder = temp.path().join("Users/42");
    std::fs::create_dir_all(&folder).unwrap();
    let mut view = Betting::default();
    s.push(200, r#"{"bets":[{"payout":"20.00","status":"won"}]}"#);
    s.push(
        200,
        r#"{"balance":"1020.00","ledger":[{"amount":"20.00"}]}"#,
    );
    s.push(200, r#"{"leaderboard":[{"username":"driver"}]}"#);
    s.push(200,r#"{"success":true,"books":[{"eligible":true,"race_id":99,"round_number":2,"season_id":3}],"next_after":99}"#);
    s.push(200, r#"{"success":true,"books":[],"next_after":0}"#);
    view.tab = Tab::Mine;
    view.load(&api, &folder, 0);
    wait(&mut view);
    assert_eq!(view.list[0]["payout"], "20.00");
    view.tab = Tab::Wallet;
    view.load(&api, &folder, 0);
    wait(&mut view);
    assert_eq!(view.balance.as_deref(), Some("1020.00"));
    view.tab = Tab::Rank;
    view.load(&api, &folder, 0);
    wait(&mut view);
    assert_eq!(view.list[0]["username"], "driver");
    view.tab = Tab::Refunds;
    view.load(&api, &folder, 0);
    wait(&mut view);
    assert!(eligible(&view.list[0]));
    let book = view.list[0].clone();
    view.load(&api, &folder, view.cursor);
    wait(&mut view);
    assert_eq!(view.list.len(), 1);
    let read = s.take();
    assert_eq!(
        read.iter().map(|q| q.target.as_str()).collect::<Vec<_>>(),
        [
            "/api/betting/bets",
            "/api/betting/wallet",
            "/api/betting/leaderboard",
            "/api/championship/secure/refundable-books?after=0",
            "/api/championship/secure/refundable-books?after=99"
        ]
    );
    assert!(refund(&api, &book, " ").is_err());
    assert!(refund(&api, &json!({"eligible":false}), "Cancelled").is_err());
    assert!(s.take().is_empty());
    s.push(409, r#"{"code":"result_exists"}"#);
    assert!(refund(&api, &book, "Race cancelled").is_err());
    s.take();
    s.push(200, r#"{"success":true,"replayed":true}"#);
    assert!(refund(&api, &book, "  Race cancelled  ").is_ok());
    let sent = s.take();
    assert_eq!(
        sent[0].target,
        "/api/championship/secure/seasons/3/rounds/2/void"
    );
    assert_eq!(
        serde_json::from_slice::<Value>(&sent[0].body).unwrap(),
        json!({"confirm":true,"reason":"Race cancelled"})
    );
    view.tab = Tab::Rank;
    view.load(&api, &temp.path().join("Users/7"), 0);
    assert!(view.job.is_none());
    assert!(s.take().is_empty());
}
