//! Personal activity, unread counts and the desktop HUD for the signed-in profile.
use super::{Api, SocialClient, L};
use pitcrew_services::api::SetupCapabilityAuth;
use pitcrew_voice::notifications::Notice;
use std::{
    collections::{BTreeMap, VecDeque},
    sync::{mpsc, Arc, Weak},
    time::{Duration, Instant},
};

#[derive(Default)]
pub(super) struct Activity {
    bound: Option<Weak<SetupCapabilityAuth>>,
    pub(super) connected: bool,
    pending: Option<mpsc::Receiver<(u64, Counts)>>,
    revision: u64,
    due: Option<Instant>,
    friends: usize,
    teams: usize,
    waiting_announced: bool,
    unread: BTreeMap<i32, usize>,
    ids: VecDeque<(i32, i64)>,
    recent: VecDeque<String>,
    refresh_lists: bool,
    refresh_chat: Option<i32>,
}
#[derive(Default)]
struct Counts {
    friends: Option<usize>,
    teams: Option<usize>,
    chats: Option<Vec<(i32, usize, String, String)>>,
}
fn chat_line(from: &str, body: &str) -> String {
    L::get_args(
        "ui.chat.new_message",
        &[
            from.to_owned().into(),
            body.chars().take(60).collect::<String>().into(),
        ],
    )
}
fn owns(api: &Api, auth: &Arc<SetupCapabilityAuth>) -> bool {
    api.capability_auth().is_some_and(|a| Arc::ptr_eq(&a, auth))
}
pub(super) fn client_for(auth: &Arc<SetupCapabilityAuth>) -> SocialClient {
    let base = auth.base_url.clone();
    let token = auth.token.clone();
    SocialClient::new(move || base.clone(), move || Some(token.clone()))
}
impl Activity {
    pub(super) fn bind(&mut self, auth: Option<&Arc<SetupCapabilityAuth>>) {
        let same = match (self.bound.as_ref(), auth) {
            (Some(old), Some(a)) => old.ptr_eq(&Arc::downgrade(a)),
            (None, None) => true,
            _ => false,
        };
        if !same {
            *self = Self {
                bound: auth.map(Arc::downgrade),
                due: auth.map(|_| Instant::now() + Duration::from_secs(20)),
                ..Self::default()
            };
        }
    }
    fn dirty(&mut self) {
        self.revision = self.revision.wrapping_add(1);
        let due = Instant::now() + Duration::from_millis(300);
        self.due = Some(self.due.map_or(due, |scheduled| scheduled.min(due)));
    }
    pub(super) fn waiting(&mut self, friends: Option<usize>, teams: Option<usize>) {
        if let Some(n) = friends { self.friends = n; }
        if let Some(n) = teams { self.teams = n; }
    }

    pub(super) fn waiting_count(&self) -> usize {
        self.friends.saturating_add(self.teams)
    }

    pub(super) fn reopen(&mut self, chat: Option<i32>) {
        self.refresh_chat = chat.filter(|&id| id > 0);
        self.refresh_lists = true;
    }

    pub(super) fn reload_lists(&mut self) {
        self.refresh_lists = true;
    }

    pub(super) fn read(&mut self, id: i32) {
        self.unread.remove(&id);
        self.dirty();
    }
    fn record(&mut self, line: String, hud: &mut Vec<String>) {
        if self.recent.len() == 80 {
            self.recent.pop_front();
        }
        self.recent.push_back(line.clone());
        hud.push(line);
    }
    pub(super) fn event(&mut self, n: Notice, visible_chat: Option<i32>, hud: &mut Vec<String>) {
        match n {
            Notice::Connected => {
                self.connected = true;
                self.refresh_lists = true;
                self.refresh_chat = visible_chat;
                self.dirty();
            }
            Notice::Disconnected => {
                if self.connected {
                    self.connected = false;
                    self.dirty();
                }
            }
            Notice::Presence { .. } => self.refresh_lists = true,
            Notice::Friend { accepted } => {
                self.record(
                    L::get(if accepted {
                        "ui.social.push_friends"
                    } else {
                        "ui.social.push_request"
                    }),
                    hud,
                );
                self.refresh_lists = true;
                self.dirty();
            }
            Notice::Team => {
                self.record(L::get("ui.social.push_team"), hud);
                self.refresh_lists = true;
                self.dirty();
            }
            Notice::Message {
                conversation,
                id,
                from,
                text,
                own,
            } => {
                if id > 0 {
                    if self.ids.contains(&(conversation, id)) {
                        return;
                    }
                    if self.ids.len() == 128 {
                        self.ids.pop_front();
                    }
                    self.ids.push_back((conversation, id));
                }
                self.refresh_lists = true;
                if visible_chat == Some(conversation) {
                    self.refresh_chat = Some(conversation);
                } else if !own {
                    let count = self.unread.entry(conversation).or_default();
                    *count = count.saturating_add(1);
                    self.record(chat_line(&from, &text), hud);
                }
                self.dirty();
            }
        }
    }
    fn merge(&mut self, counts: Counts, visible_chat: Option<i32>, hud: &mut Vec<String>) {
        let got_waiting = counts.friends.is_some() && counts.teams.is_some();
        self.waiting(counts.friends, counts.teams);
        if got_waiting && !self.waiting_announced {
            self.waiting_announced = true;
            let waiting = self.friends.saturating_add(self.teams);
            if waiting > 0 {
                self.record(
                    L::get_args("ui.social.waiting_count", &[(waiting as i64).into()]),
                    hud,
                );
            }
        }
        if let Some(rows) = counts.chats {
            let mut current = BTreeMap::new();
            for (id, number, name, last) in rows {
                if number == 0 {
                    continue;
                }
                if Some(id) != visible_chat && number > self.unread.get(&id).copied().unwrap_or(0) {
                    self.record(chat_line(&name, &last), hud);
                }
                current.insert(id, number);
            }
            self.unread = current;
        }
    }
    pub(super) fn reconcile(
        &mut self,
        api: &Api,
        visible_chat: Option<i32>,
        hud: &mut Vec<String>,
    ) {
        let Some(auth) = api.capability_auth() else {
            return;
        };
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok((revision, result)) => {
                    self.pending = None;
                    if revision == self.revision {
                        let retry = result.chats.is_none()
                            || result.friends.is_none()
                            || result.teams.is_none()
                            || !self.connected;
                        self.merge(result, visible_chat, hud);
                        self.due = retry.then(|| Instant::now() + Duration::from_secs(30));
                    }
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.pending = None;
                    self.due = Some(Instant::now() + Duration::from_secs(30));
                }
                Err(mpsc::TryRecvError::Empty) => return,
            }
        }
        if !self.due.is_some_and(|t| t <= Instant::now()) {
            return;
        }
        self.due = None;
        let revision = self.revision;
        let api = api.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        self.pending = Some(rx);
        std::thread::spawn(move || {
            if !owns(&api, &auth) {
                return;
            }
            let social = client_for(&auth);
            let friends = social.friend_requests().map(|r| r.incoming.len());
            if !owns(&api, &auth) {
                return;
            }
            let teams = social.my_teams().map(|r| r.waiting.len());
            if !owns(&api, &auth) {
                return;
            }
            let chats = api.get_conversations().map(|rows| {
                rows.into_iter()
                    .filter_map(|row| {
                        let id = i32::try_from(row.get("id")?.as_i64()?).ok()?;
                        let count = usize::try_from(row.get("unread_count")?.as_i64()?).ok()?;
                        (id > 0).then(|| {
                            (
                                id,
                                count,
                                row.get("partner_name")
                                    .and_then(|v| v.as_str())
                                    .unwrap_or_default()
                                    .into(),
                                row.get("last_message")
                                    .and_then(|v| v.as_str())
                                    .unwrap_or_default()
                                    .into(),
                            )
                        })
                    })
                    .collect()
            });
            if owns(&api, &auth) {
                let _ = tx.send((
                    revision,
                    Counts {
                        friends,
                        teams,
                        chats,
                    },
                ));
            }
        });
    }
    pub(super) fn refresh(&mut self, chat: Option<i32>) -> (bool, bool) {
        if self.refresh_chat.take().is_some_and(|id| Some(id) == chat) {
            return (true, false);
        }
        (false, std::mem::take(&mut self.refresh_lists))
    }
    pub(super) fn count(&self) -> usize {
        self.unread.values().copied().fold(
            self.friends.saturating_add(self.teams),
            usize::saturating_add,
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn message(id: i64, own: bool) -> Notice {
        Notice::Message {
            conversation: 12,
            id,
            from: "Alex".into(),
            text: "Turn two".into(),
            own,
        }
    }
    #[test]
    fn visible_and_own_messages_refresh_without_hud_and_pushes_are_deduplicated() {
        let mut feed = Activity::default();
        let mut hud = Vec::new();
        feed.event(message(1, false), Some(12), &mut hud);
        assert_eq!(feed.refresh(Some(12)), (true, false));
        assert!(hud.is_empty());
        feed.event(message(2, true), None, &mut hud);
        assert!(hud.is_empty());
        assert_eq!(feed.count(), 0);
        feed.event(message(3, false), None, &mut hud);
        feed.event(message(3, false), None, &mut hud);
        assert_eq!(hud.len(), 1);
        assert_eq!(feed.count(), 1);
        feed.merge(
            Counts {
                friends: Some(2),
                teams: Some(1),
                chats: Some(vec![(12, 1, "Alex".into(), "Turn two".into())]),
            },
            None,
            &mut hud,
        );
        assert_eq!(feed.count(), 4);
        assert_eq!(hud.len(), 2);
        feed.merge(
            Counts {
                chats: Some(vec![(12, 3, "Alex".into(), "More".into())]),
                ..Default::default()
            },
            None,
            &mut hud,
        );
        assert_eq!(feed.count(), 6);
        assert_eq!(hud.len(), 3);
        feed.read(12);
        assert_eq!(feed.count(), 3);
    }
    #[test]
    fn distinct_login_discards_old_counts_and_events() {
        let a = Arc::new(SetupCapabilityAuth {
            base_url: "https://fixture.invalid".into(),
            user: 8,
            token: "fixture".into(),
        });
        let b = Arc::new(SetupCapabilityAuth {
            base_url: a.base_url.clone(),
            user: a.user,
            token: "fixture2".into(),
        });
        let mut feed = Activity::default();
        feed.bind(Some(&a));
        let mut hud = vec![];
        feed.event(message(7, false), None, &mut hud);
        feed.bind(Some(&a));
        assert_eq!(feed.count(), 1);
        feed.bind(Some(&b));
        assert_eq!(feed.count(), 0);
        assert!(feed.recent.is_empty());
    }
    #[test]
    fn loopback_rest_reconciles_all_three_counts_and_a_new_dm_is_only_created_on_send() {
        use crate::community::Chat;
        use crate::profile_sync::test_server::TestServer;
        let server = TestServer::start();
        let api = Arc::new(pitcrew_services::api::PitCrewApiClient::new());
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"A","token":"fixture-only"}"#,
        );
        assert!(api.login("A", "fixture", None).success);
        server.take();
        let mut feed = Activity::default();
        feed.bind(api.capability_auth().as_ref());
        feed.due = Some(Instant::now());
        feed.connected = true;
        server.push(200, r#"{"incoming":[{"id":12}],"outgoing":[{"id":90}]}"#);
        server.push(200, r#"{"waiting":[{"id":29},{"id":30}]}"#);
        server.push(200,r#"{"conversations":[{"id":7,"unread_count":3,"other_user":{"id":15,"username":"Alex"},"last_message":"Hello"}]}"#);
        let mut hud = Vec::new();
        for _ in 0..200 {
            feed.reconcile(&api, None, &mut hud);
            if feed.count() > 0 {
                break;
            }
            std::thread::sleep(Duration::from_millis(5));
        }
        assert_eq!(feed.count(), 6);
        assert_eq!(hud.len(), 2);
        let got = server.take();
        assert_eq!(
            got.iter().map(|r| r.target.as_str()).collect::<Vec<_>>(),
            [
                "/api/friends/requests",
                "/api/teams/mine",
                "/api/conversations"
            ]
        );
        assert!(got
            .iter()
            .all(|r| r.header("Authorization") == Some("Bearer fixture-only")));
        assert!(feed.due.is_none());
        server.push(200, r#"{"conversations":[]}"#);
        let chat = Chat::direct(&api, 15, "Alex".into()).unwrap();
        let got = server.take();
        assert_eq!(got.len(), 1);
        assert_eq!(got[0].method, "GET");
        assert_eq!(chat.peer, Some(15));
        server.push(200, r#"{"conversation_id":71}"#);
        server.push(201, r#"{"success":true}"#);
        assert_eq!(
            api.send_chat_for_profile(&api.capability_auth().unwrap(), chat.id, chat.peer, "Hi Alex"),
            (71, true)
        );
        let got = server.take();
        assert_eq!(
            got.iter().map(|r| r.target.as_str()).collect::<Vec<_>>(),
            ["/api/conversations", "/api/conversations/71/messages"]
        );
        assert!(got.iter().all(|r| r.method == "POST"));
    }
}
