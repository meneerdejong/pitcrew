//! A localhost Engine.IO server for the two transports, with the same REST/socket payloads as Flask.
use super::*;
use futures_util::{SinkExt, StreamExt};
use serde_json::json;
use std::collections::HashMap;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream},
    time::{sleep, timeout},
};
use tokio_tungstenite::{accept_async, tungstenite::Message};

const TOKEN: &str = "fixture-only/+voice";
const OPEN: &str = r#"0{"sid":"fixture","pingInterval":25000,"pingTimeout":20000,"upgrades":[],"maxPayload":100000}"#;

type Mailbox = (
    mpsc::Sender<String>,
    tokio::sync::Mutex<mpsc::Receiver<String>>,
);
struct Server {
    polling: bool,
    outcome: &'static str,
    joins: AtomicUsize,
    leaves: AtomicUsize,
    muted: AtomicUsize,
    handshakes: AtomicUsize,
    polling_sessions: Mutex<HashMap<String, Arc<Mailbox>>>,
}

impl Server {
    fn packet(&self, packet: &str) -> Option<String> {
        if packet == "40" {
            return Some(r#"40{"sid":"fixture"}"#.into());
        }
        if packet == r#"42["join_chat"]"# {
            return Some(format!(
                "42{}",
                json!(["new_message",{"conversation_id":19,"message":{"id":21,"sender_name":"Driver","body":"Turn 4"}}])
            ));
        }
        let (name, value): (String, Value) =
            serde_json::from_str(packet.strip_prefix("42")?).ok()?;
        let room = id(&value, "channel_id").expect("room id");
        assert!(matches!(room, 4 | 5 | 6 | 7));
        match name.as_str() {
            "join_voice_channel" => {
                self.joins.fetch_add(1, Ordering::SeqCst);
                Some(format!(
                    "42{}",
                    json!([if room == 7 {"voice_channel_full"} else {self.outcome},{"channel_id":room,"user_id":8,"username":"Driver","participants":[{"user_id":8,"username":"Driver"}]}])
                ))
            }
            "leave_voice_channel" => {
                self.leaves.fetch_add(1, Ordering::SeqCst);
                None
            }
            "audio_state_changed" => {
                assert_eq!(value["is_muted"], true);
                assert_eq!(value["is_talking"], false);
                self.muted.fetch_add(1, Ordering::SeqCst);
                None
            }
            _ => panic!("unexpected signaling event"),
        }
    }

    async fn serve(&self, mut conn: TcpStream) {
        let mut bytes = vec![0; 16384];
        let n = loop {
            let Ok(n) = conn.peek(&mut bytes).await else {
                return;
            };
            if n == 0 || n >= bytes.len() {
                return;
            }
            if bytes[..n].windows(4).any(|s| s == b"\r\n\r\n") {
                break n;
            }
            sleep(Duration::from_millis(1)).await;
        };
        let request = String::from_utf8_lossy(&bytes[..n]);
        let Some(info) = request.lines().next() else {
            return;
        };
        let mut words = info.split_whitespace();
        let method = words.next().unwrap();
        let url = url::Url::parse(&format!("http://127.0.0.1{}", words.next().unwrap())).unwrap();
        let query: HashMap<_, _> = url.query_pairs().collect();
        let handshake = url.path() == "/socket.io/" && !query.contains_key("sid");
        if handshake {
            assert_eq!(query.get("EIO").map(|v| v.as_ref()), Some("4"));
            assert!(query.get("token").is_some_and(|s| s == TOKEN));
            self.handshakes.fetch_add(1, Ordering::SeqCst);
        } else {
            assert!(!query.contains_key("token"));
        }
        if query.get("transport").is_some_and(|s| s == "websocket") && !self.polling {
            let mut socket = accept_async(conn).await.unwrap();
            socket.send(Message::Text(OPEN.into())).await.unwrap();
            while let Some(Ok(Message::Text(packet))) = socket.next().await {
                if let Some(reply) = self.packet(&packet) {
                    if socket.send(Message::Text(reply)).await.is_err() {
                        break;
                    }
                }
                if packet == "41" {
                    break;
                }
            }
            return;
        }
        let header_len = request.find("\r\n\r\n").unwrap() + 4;
        let length: usize = request
            .lines()
            .find_map(|s| {
                s.split_once(':')
                    .filter(|(k, _)| k.eq_ignore_ascii_case("content-length"))
                    .and_then(|(_, v)| v.trim().parse().ok())
            })
            .unwrap_or(0);
        assert!(length < 8000);
        let mut consumed = vec![0; header_len + length];
        conn.read_exact(&mut consumed).await.unwrap();
        let auth = format!("authorization: bearer {TOKEN}").to_lowercase();
        let mut status = "200 OK";
        let result = match (method, url.path()) {
            ("POST", "/api/login") => {
                json!({"username":"driver","user_id":8,"token":TOKEN}).to_string()
            }
            ("GET", "/api/voice/public-room") => {
                assert!(request.to_lowercase().contains(&auth));
                json!({"channel_id":4,"name":"Fixture lobby","kind":"lobby"}).to_string()
            }
            ("GET", "/api/voice/ice-config") => {
                assert!(request.to_lowercase().contains(&auth));
                json!({"success":true,"ice_servers":[]}).to_string()
            }
            ("GET", "/socket.io/") if query.get("transport").is_some_and(|s| s == "websocket") => {
                status = "400 Bad Request";
                String::new()
            }
            ("GET", "/socket.io/") if handshake => {
                let sid = format!("poll-{}", self.handshakes.load(Ordering::SeqCst));
                let (tx, rx) = mpsc::channel(16);
                self.polling_sessions
                    .lock()
                    .unwrap()
                    .insert(sid.clone(), Arc::new((tx, tokio::sync::Mutex::new(rx))));
                OPEN.replace("fixture", &sid)
            }
            ("GET" | "POST", "/socket.io/") => {
                let sid = query.get("sid").unwrap().as_ref();
                let session = self.polling_sessions.lock().unwrap().get(sid).cloned();
                if let Some(session) = session {
                    if method == "GET" {
                        let p = session.1.lock().await.recv().await;
                        p.unwrap_or_else(|| "1".into())
                    } else {
                        let p = std::str::from_utf8(&consumed[header_len..]).unwrap();
                        if p == "41" {
                            self.polling_sessions.lock().unwrap().remove(sid);
                            let _ = session.0.try_send("1".into());
                        } else if let Some(reply) = self.packet(p) {
                            let _ = session.0.send(reply).await;
                        }
                        "ok".into()
                    }
                } else {
                    status = "400 Bad Request";
                    String::new()
                }
            }
            _ => {
                status = "404 Not Found";
                String::new()
            }
        };
        let reply = format!("HTTP/1.1 {status}\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\r\n{result}",result.len());
        let _ = conn.write_all(reply.as_bytes()).await;
    }
}

async fn start(polling: bool, outcome: &'static str) -> (Arc<PitCrewApiClient>, Arc<Server>) {
    let server = Arc::new(Server {
        polling,
        outcome,
        joins: 0.into(),
        leaves: 0.into(),
        muted: 0.into(),
        handshakes: 0.into(),
        polling_sessions: Mutex::new(HashMap::new()),
    });
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let handler = server.clone();
    tokio::spawn(async move {
        while let Ok((conn, _)) = listener.accept().await {
            let request = handler.clone();
            tokio::spawn(async move {
                let _ = timeout(Duration::from_secs(8), request.serve(conn)).await;
            });
        }
    });
    let api = Arc::new(PitCrewApiClient::new());
    api.set_base_url(&format!("http://127.0.0.1:{port}"));
    let client = api.clone();
    assert!(
        tokio::task::spawn_blocking(move || client.login("driver", "fixture", None).success)
            .await
            .unwrap()
    );
    (api, server)
}

async fn until(test: impl Fn() -> bool) {
    timeout(Duration::from_secs(6), async {
        while !test() {
            sleep(Duration::from_millis(10)).await
        }
    })
    .await
    .unwrap();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn websocket_room_confirmation_starts_muted_and_signout_leaves() {
    let (api, server) = start(false, "user_joined").await;
    let session = Session::start(api.clone(), Room::Public).unwrap();
    until(|| session.status().joined && server.muted.load(Ordering::SeqCst) == 1).await;
    assert_eq!(session.status().room, "Fixture lobby");
    assert!(!session.speaking());
    assert!(session.owns(&api));
    assert!(!session.owns(&Arc::new(PitCrewApiClient::new())));
    api.logout();
    assert!(!session.owns(&api));
    until(|| session.status().finished && server.leaves.load(Ordering::SeqCst) == 1).await;
    assert_eq!(
        session.microphone(true, false),
        Err("ui.voice.not_connected")
    );
    assert_eq!(server.joins.load(Ordering::SeqCst), 1);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn polling_fallback_acknowledges_full_room_without_opening_audio() {
    let (api, server) = start(true, "voice_channel_full").await;
    let session = Session::start(api, Room::Public).unwrap();
    until(|| session.status().finished).await;
    assert_eq!(session.status().message, "ui.voice.room_full");
    assert!(!session.status().joined && !session.speaking());
    assert_eq!(server.handshakes.load(Ordering::SeqCst), 2);
    assert_eq!(server.muted.load(Ordering::SeqCst), 0);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn server_can_refuse_a_locked_room_or_revoke_a_login() {
    for (event, reason) in [
        ("voice_channel_locked", "ui.voice.room_locked"),
        ("session_revoked", "ui.voice.rejected"),
    ] {
        let (api, _) = start(false, event).await;
        let session = Session::start(api.clone(), Room::Public).unwrap();
        until(|| session.status().finished).await;
        assert_eq!(session.status().message, reason);
        assert_eq!(api.is_logged_in(), event != "session_revoked");
    }
}

#[test]
fn accepts_tls_or_the_loopback_fixture_only() {
    assert!(socket::endpoint("https://voice.example").is_ok());
    for bad in [
        "http://voice.example",
        "https://name:password@voice.example",
        "file:///tmp/voice",
    ] {
        assert!(socket::endpoint(bad).is_err());
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn chat_push_uses_an_authenticated_socket_without_a_microphone_and_shares_the_voice_socket() {
    use crate::notifications::{Notice, Notices, Watcher};
    for polling in [false, true] {
        let (api, server) = start(polling, "user_joined").await;
        let bus = Notices::default();
        let watcher = Watcher::start(api.clone(), bus.clone()).unwrap();
        until(||bus.drain().iter().any(|e|matches!(e,Notice::Message{conversation:19,id:21,from,text,own:false} if from=="Driver" && text=="Turn 4"))).await;
        assert_eq!(server.joins.load(Ordering::SeqCst), 0);
        watcher.stop();
        until(|| watcher.finished()).await;
        drop(watcher);
        let earlier = server.handshakes.load(Ordering::SeqCst);
        let session =
            Session::start_with_notifications(api.clone(), Room::Public, Some(bus.clone()))
                .unwrap();
        until(|| session.status().joined).await;
        assert!(bus.drain().iter().any(|e| matches!(
            e,
            Notice::Message {
                conversation: 19,
                ..
            }
        )));
        assert_eq!(
            server.handshakes.load(Ordering::SeqCst) - earlier,
            if polling { 2 } else { 1 }
        );
        assert!(!session.speaking());
        api.logout();
        until(|| session.status().finished).await;
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn race_and_team_share_a_socket_and_change_or_leave_independently() {
    let (api, server) = start(false, "user_joined").await;
    let session = Session::start(api.clone(), Room::Public).unwrap();
    until(|| session.status().joined).await;
    let join = |id| {
        session
            .join(Channel {
                id,
                name: format!("Team {id}"),
                team: true,
            })
            .unwrap()
    };
    join(5);
    until(|| session.status().rooms.len() == 2).await;
    assert!(!session.speaking());
    assert_eq!(session.status().channel(false).unwrap().id, 4);
    assert_eq!(session.status().channel(true).unwrap().id, 5);
    join(6);
    until(|| session.status().rooms.contains_key(&6)).await;
    assert_eq!(session.status().rooms.len(), 2);
    assert!(!session.status().rooms.contains_key(&5));
    assert_eq!(
        session.transmit(5, true, true),
        Err("ui.voice.not_connected")
    );
    session.leave_channel(6).unwrap();
    until(|| session.status().rooms.len() == 1).await;
    assert_eq!(session.status().channel(false).unwrap().id, 4);
    assert_eq!(server.handshakes.load(Ordering::SeqCst), 1);
    join(7);
    until(|| session.status().message == "ui.voice.room_full").await;
    assert_eq!(session.status().channel(false).unwrap().id, 4);
    assert_eq!(
        session.transmit(7, true, true),
        Err("ui.voice.not_connected")
    );
    api.logout();
    until(|| session.status().finished).await;
    assert_eq!(server.leaves.load(Ordering::SeqCst), 3);
    assert!(session.status().rooms.is_empty());
}

#[test]
fn a_shared_peer_is_heard_once_and_only_selected_members_receive_audio() {
    let mut status = Status::default();
    for (id, team) in [(4, false), (5, true)] {
        status.rooms.insert(
            id,
            Channel {
                id,
                team,
                name: format!("{id}"),
            },
        );
    }
    for (user, room) in [(12, 4), (13, 4), (13, 5), (14, 5)] {
        status
            .users
            .entry(user)
            .or_default()
            .update(room, false, false);
    }
    assert_eq!(status.users.len(), 3);
    assert_eq!(status.recipients(4), [12, 13]);
    assert_eq!(status.recipients(5), [13, 14]);
    assert!(status.recipients(6).is_empty());
    assert!(!status.remove_peer(13, 4));
    assert_eq!(status.recipients(4), [12]);
    assert_eq!(status.recipients(5), [13, 14]);
    assert!(status.remove_peer(13, 5));
    assert_eq!(status.recipients(5), [14]);
}
