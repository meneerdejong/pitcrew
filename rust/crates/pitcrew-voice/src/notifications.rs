//! Personal Socket.IO events over the same authenticated signaling transport as voice.
use crate::socket::{self, Socket};
use pitcrew_services::api::{PitCrewApiClient, SetupCapabilityAuth};
use serde_json::Value;
use std::{
    collections::VecDeque,
    sync::{Arc, Mutex},
    thread::JoinHandle,
    time::Duration,
};
use tokio::sync::watch;
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Notice {
    Connected,
    Disconnected,
    Friend {
        accepted: bool,
    },
    Team,
    Message {
        conversation: i32,
        id: i64,
        from: String,
        text: String,
        own: bool,
    },
    Presence {
        user: i32,
        online: bool,
    },
}
#[derive(Clone, Default)]
pub struct Notices(Arc<Mutex<VecDeque<Notice>>>);
impl Notices {
    pub fn disconnected(&self) {
        self.push(Notice::Disconnected);
    }
    pub fn drain(&self) -> Vec<Notice> {
        self.0.lock().unwrap().drain(..).collect()
    }
    pub(crate) fn push(&self, n: Notice) {
        let mut q = self.0.lock().unwrap();
        if q.len() >= 64 {
            q.pop_front();
        }
        q.push_back(n);
    }
    pub(crate) fn receive(&self, name: &str, v: &Value) {
        let number = |v: &Value| v.as_i64().or_else(|| v.as_str()?.parse().ok());
        let Some(n) = (match name {
            "friend_changed" => Some(Notice::Friend {
                accepted: v["status"] == "friends",
            }),
            "team_changed" => Some(Notice::Team),
            "user_online" | "user_offline" => number(&v["user_id"])
                .and_then(|id| i32::try_from(id).ok())
                .filter(|id| *id > 0)
                .map(|user| Notice::Presence {
                    user,
                    online: name == "user_online",
                }),
            "new_message" | "own_message" => number(&v["conversation_id"])
                .and_then(|n| i32::try_from(n).ok())
                .filter(|id| *id > 0)
                .map(|conversation| {
                    let m = &v["message"];
                    Notice::Message {
                        conversation,
                        id: number(&m["id"]).unwrap_or(0),
                        from: m["sender_name"]
                            .as_str()
                            .unwrap_or("")
                            .chars()
                            .take(100)
                            .collect(),
                        text: m["body"].as_str().unwrap_or("").chars().take(60).collect(),
                        own: name == "own_message",
                    }
                }),
            _ => None,
        }) else {
            return;
        };
        self.push(n);
    }
    pub(crate) async fn join(&self, s: &mut Socket) -> Result<(), ()> {
        s.send("42[\"join_chat\"]".to_string()).await?;
        self.push(Notice::Connected);
        Ok(())
    }
}
pub struct Watcher {
    stop: watch::Sender<bool>,
    task: Option<JoinHandle<()>>,
}
impl Watcher {
    pub fn start(api: Arc<PitCrewApiClient>, notices: Notices) -> Option<Self> {
        let auth = api.capability_auth()?;
        let endpoint = socket::endpoint(&auth.base_url).ok()?;
        let (stop, mut end) = watch::channel(false);
        let task = std::thread::Builder::new()
            .name("pitcrew-community-events".into())
            .spawn(move || {
                let Ok(runtime) = tokio::runtime::Builder::new_current_thread()
                    .enable_all()
                    .build()
                else {
                    return;
                };
                runtime.block_on(watch_account(api, auth, endpoint, notices, &mut end));
            })
            .ok()?;
        Some(Self {
            stop,
            task: Some(task),
        })
    }
    pub fn stop(&self) {
        self.stop.send_replace(true);
    }
    pub fn finished(&self) -> bool {
        self.task.as_ref().is_none_or(|t| t.is_finished())
    }
}
impl Drop for Watcher {
    fn drop(&mut self) {
        self.stop();
        if let Some(t) = self.task.take() {
            let _ = t.join();
        }
    }
}
fn owns(api: &PitCrewApiClient, auth: &Arc<SetupCapabilityAuth>) -> bool {
    api.capability_auth().is_some_and(|a| Arc::ptr_eq(&a, auth))
}
async fn watch_account(
    api: Arc<PitCrewApiClient>,
    auth: Arc<SetupCapabilityAuth>,
    endpoint: url::Url,
    notices: Notices,
    end: &mut watch::Receiver<bool>,
) {
    let mut delay = 1;
    while !*end.borrow() && owns(&api, &auth) {
        let connection = tokio::select! {
            biased;
            _ = end.changed() => break,
            connection = Socket::connect(&endpoint,&auth.token) => connection,
        };
        let mut joined = false;
        if let Ok(mut socket) = connection {
            let finished = tokio::select! {
                biased;
                _ = end.changed() => true,
                done = listen(&api,&auth,&notices,&mut socket,&mut joined) => done,
            };
            if *end.borrow() {
                let _ = tokio::time::timeout(Duration::from_millis(300), socket.send("41".into()))
                    .await;
            }
            if finished {
                break;
            }
        }
        if joined {
            delay = 1;
        }
        notices.push(Notice::Disconnected);
        tokio::select! {
            _ = end.changed() => break,
            _ = tokio::time::sleep(Duration::from_secs(delay)) => {}
        }
        delay = (delay * 2).min(30);
    }
}
async fn listen(
    api: &PitCrewApiClient,
    auth: &Arc<SetupCapabilityAuth>,
    notices: &Notices,
    s: &mut Socket,
    joined: &mut bool,
) -> bool {
    if s.send("40".into()).await.is_err() {
        return false;
    }
    let mut time = tokio::time::interval(Duration::from_millis(250));
    let mut deadline = tokio::time::Instant::now() + Duration::from_secs(12);
    loop {
        tokio::select! {
            _ = time.tick() => {
                if !owns(api,auth) {return true;}
            }
            _ = tokio::time::sleep_until(deadline) => return false,
            packet = s.incoming.recv() => {
                let Some(packet)=packet else {return false;};
                if let Some(ping)=packet.strip_prefix('2') {
                    if s.send(format!("3{ping}")).await.is_err(){return false;}
                } else if packet=="1" || packet=="41" || packet.starts_with("44") {
                    return false;
                } else if packet.starts_with("40") {
                    if notices.join(s).await.is_err(){return false;}
                    *joined=true;
                } else if let Some(body)=packet.strip_prefix("42") {
                    if let Ok((name,data))=serde_json::from_str::<(String,Value)>(body) {
                        if name=="session_revoked" {
                            api.invalidate_session(Some(&auth.token));
                            return true;
                        }
                        if *joined {notices.receive(&name,&data);}
                    }
                }
                if *joined {deadline=tokio::time::Instant::now()+Duration::from_secs(60);}
            }
        }
    }
}
