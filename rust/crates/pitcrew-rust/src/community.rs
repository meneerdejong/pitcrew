//! Social data belongs to the signed-in profile. Requests run away from the render
//! thread. Returning to the guest profile discards every result and pending draft.
//!
//! The page is the C# Community tab (MainWindow.xaml "DASH TAB 4: Chat & Community"): the sub-tabs Paddock, Text,
//! Voice, Forum, Players and teams, Showroom, with the refresh button on the right.
use eframe::egui;
use pitcrew_services::api::social::{
    FriendRequests, MyTeams, SocialClient, SocialPlayer, SocialTeam,
};
use pitcrew_services::api::PitCrewApiClient;
use pitcrew_services::phrases::L;
use std::collections::BTreeMap;
use std::sync::{mpsc, Arc};
use std::time::{Duration, Instant};

mod notifications;
mod player;
mod forum;
mod gallery;
mod paddock;
mod leaderboard;
mod quiz;
mod chat_page;
mod social_page;
#[cfg(test)]
mod tests;
pub(crate) mod style;

const PRIVACY: [&str;4] = ["stats","sessions","teams","presets"];
fn load_privacy(s: &SocialClient, _: &PitCrewApiClient) -> Option<Reply> {
    let show=s.my_privacy()?; Some(Reply::Privacy(PRIVACY.map(|key| show.get(key).copied().unwrap_or(true))))
}

type Api = Arc<PitCrewApiClient>;
type Request = Box<dyn FnOnce(&SocialClient, &PitCrewApiClient) -> Option<Reply> + Send>;

/// A player the server counts as online: id, name, and whether the app (🎮) or the website (🌐) saw them last.
#[derive(Clone)]
pub(crate) struct Online {
    pub id: i32,
    pub name: String,
    pub app: bool,
}

struct Conversation {
    id: i32,
    partner: String,
    peer: Option<i32>,
    unread: i64,
    last: String,
}

struct Lists {
    friends: Option<Vec<SocialPlayer>>,
    requests: Option<FriendRequests>,
    teams: Option<MyTeams>,
    members: BTreeMap<i32, Vec<SocialPlayer>>,
    conversations: Option<Vec<Conversation>>,
    online: Option<Vec<Online>>,
}

impl Lists {
    fn read(client: &SocialClient, api: &PitCrewApiClient, expanded: &[i32]) -> Self {
        let conversations = api.get_conversations().map(|rows| {
            rows.iter()
                .filter_map(|row| {
                    let id = i32::try_from(row.get("id")?.as_i64()?).ok()?;
                    if id <= 0 { return None; }
                    Some(Conversation {
                        peer: row.get("other_user_id").and_then(|v| v.as_i64())
                            .and_then(|id| i32::try_from(id).ok()).filter(|&id| id > 0),
                        id,
                        partner: row.get("partner_name").and_then(|v| v.as_str()).unwrap_or("?").to_owned(),
                        unread: row.get("unread_count").and_then(|v| v.as_i64()).unwrap_or(0),
                        last: row.get("last_message").and_then(|v| v.as_str()).unwrap_or_default().to_owned(),
                    })
                })
                .collect()
        });
        let online = api.get_online_users().map(|rows| {
            rows.iter()
                .map(|row| Online {
                    id: row.get("user_id").and_then(|v| v.as_i64()).and_then(|n| i32::try_from(n).ok()).unwrap_or(0),
                    name: row.get("username").and_then(|v| v.as_str()).unwrap_or("?").to_owned(),
                    app: row.get("last_active_source").and_then(|v| v.as_str()) == Some("app"),
                })
                .collect()
        });
        // Let conversations, friends and teams recover independently if one endpoint fails.
        let friends = client.friends();
        let requests = client.friend_requests();
        let teams = client.my_teams();
        let mut members = BTreeMap::new();
        if let Some(mine) = &teams {
            for team in mine.teams.iter().filter(|t| expanded.contains(&t.id)) {
                if let Some(players) = client.team_members(team.id) {
                    members.insert(team.id, players);
                }
            }
        }
        Self { friends, requests, teams, members, conversations, online }
    }
}

struct Message {
    sender: String,
    body: String,
    when: String,
    mine: bool,
}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
enum DraftKey {
    Player(i32),
    Conversation(i32),
}

struct Chat {
    id: i32,
    peer: Option<i32>,
    title: String,
    messages: Option<Vec<Message>>,
}
impl Chat {
    fn key(&self) -> DraftKey {
        self.peer.map_or(DraftKey::Conversation(self.id), DraftKey::Player)
    }

    fn direct(api: &PitCrewApiClient, user: i32, title: String) -> Option<Self> {
        if user <= 0 || Some(user) == api.user_id() { return None; }
        let rows = api.get_conversations()?;
        if let Some(id) = rows.iter()
            .find(|r| r.get("other_user_id").and_then(|v| v.as_i64()) == Some(user.into()))
            .and_then(|r| i32::try_from(r.get("id")?.as_i64()?).ok())
        {
            return Self::read(api, id, title, Some(user));
        }
        Some(Self { id: 0, peer: Some(user), title, messages: Some(Vec::new()) })
    }

    fn read(api: &PitCrewApiClient, id: i32, title: String, peer: Option<i32>) -> Option<Self> {
        if id <= 0 { return None; }
        let messages: Option<Vec<Message>> = api.get_messages(id).map(|rows| {
            rows.into_iter()
                .map(|row| {
                    let text = |k| {
                        row.get(k)
                            .and_then(|v: &serde_json::Value| v.as_str())
                            .unwrap_or_default()
                            .to_owned()
                    };
                    let mine = row.get("is_mine").is_some_and(|v| v.as_bool() == Some(true) || v.as_i64().is_some_and(|n| n != 0));
                    Message { sender: text("sender_name"), body: text("body"), when: text("created_at"), mine }
                })
                .collect()
        });
        Some(Self { id, peer, title, messages })
    }

    fn reload(&self) -> Request {
        open_chat(self.id, self.title.clone(), self.peer)
    }
}

enum Reply {
    Privacy([bool;4]),
    Lists(Lists),
    Players(Vec<SocialPlayer>),
    Teams(Vec<SocialTeam>),
    Members(i32, Vec<SocialPlayer>),
    TeamCreated(String, String),
    Player(player::Card),
    Chat(Chat),
    Sent { id: i32, text: String, sent: bool },
    Read(i32, bool),
    Changed(String),
    TeamVoice(i32, String),
    Error(String),
}

/// The C# sub-tabs in their order (ChatSubTabPaddock … ChatSubTabGallery).
#[derive(Clone, Copy, PartialEq, Eq, Default, Debug)]
enum Tab {
    #[default]
    Paddock,
    Text,
    Voice,
    Forum,
    Social,
    Gallery,
}
const TABS: [(Tab, &str); 6] = [
    (Tab::Paddock, "x.paddock"),
    (Tab::Text, "x.text"),
    (Tab::Voice, "x.voice"),
    (Tab::Forum, "x.forum"),
    (Tab::Social, "ui.social.tab"),
    (Tab::Gallery, "ui.social.showroom"),
];

#[derive(Default)]
pub struct Community {
    activity: notifications::Activity,
    gallery:gallery::Gallery,
    quiz:quiz::Quiz,
    paddock: paddock::Paddock,
    drivers: crate::broadcast::Drivers,
    privacy: Option<[bool;4]>,
    board: leaderboard::Leaderboard,
    forum: forum::Forum,
    tab: Tab,
    lists: Option<Lists>,
    attempted: bool,
    request: Option<mpsc::Receiver<Option<Reply>>>,
    status: String,
    person_query: String,
    team_query: String,
    team_name: String,
    team_description: String,
    people: Option<Vec<SocialPlayer>>,
    teams: Option<Vec<SocialTeam>>,
    request_tab: Tab,
    invite_pick: std::collections::BTreeMap<i32, i32>,
    player: Option<player::Card>,
    player_lifetime: Arc<()>,
    chat: Option<Chat>,
    draft: String,
    drafts: BTreeMap<DraftKey, String>,
    focus_chat: bool,
    confirmation: Option<(String, Request)>,
    team_voice: Option<(i32, String)>,
    next_poll: Option<Instant>,
}

fn change(job: impl FnOnce(&SocialClient) -> bool + Send + 'static) -> Request {
    Box::new(|s, _| job(s).then(|| Reply::Changed(String::new())))
}
fn open_chat(id: i32, title: String, peer: Option<i32>) -> Request {
    Box::new(move |_, a| Chat::read(a, id, title, peer).map(Reply::Chat))
}
/// A button as the player card draws it.
fn button(ui: &mut egui::Ui, key: &str) -> bool {
    style::small(ui, L::get(key), false).clicked()
}

impl Community {
    pub fn badge(&self)->usize{self.activity.count()}
    pub fn events(&mut self,api:&Api,events:Vec<pitcrew_voice::notifications::Notice>,visible:bool)->Vec<String>{
        self.activity.bind(api.capability_auth().as_ref());
        if !api.is_logged_in(){return Vec::new()}
        let mut hud=Vec::new();
        let chat=self.chat.as_ref().filter(|c|c.id>0 && visible && self.tab==Tab::Text).map(|c|c.id);
        for event in events{self.activity.event(event,chat,&mut hud);}
        self.activity.reconcile(api,chat,&mut hud);
        if visible && self.attempted && self.request.is_none() && matches!(self.tab,Tab::Social|Tab::Text|Tab::Voice){
            let (reload_chat,reload_lists)=self.activity.refresh(chat);
            if reload_chat{
                if let Some(c) = &self.chat { self.start(api, c.reload()); }
            }else if reload_lists{self.reload_lists(api);}
        }
        hud
    }
    fn reload_lists(&mut self, api: &Api) {
        let open: Vec<i32> = self.lists.iter().flat_map(|l| l.members.keys().copied()).collect();
        self.start(api, Box::new(move |s, a| Some(Reply::Lists(Lists::read(s, a, &open)))));
    }

    fn select_chat(&mut self, chat: Chat) {
        // A DM keeps its draft even when the first reply gives it a server conversation id.
        let next = chat.key();
        if self.chat.as_ref().is_none_or(|old| old.key() != next) {
            if let Some(old) = &self.chat {
                if !self.draft.is_empty() {
                    self.drafts.insert(old.key(), std::mem::take(&mut self.draft));
                }
            }
            self.draft = self.drafts.remove(&next).unwrap_or_default();
            self.focus_chat = true;
        }
        self.chat = Some(chat);
        self.tab = Tab::Text;
    }

    fn start(&mut self, api: &Api, job: Request) {
        let Some(binding)=api.capability_auth()else{return};
        let api = api.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        self.request_tab = self.tab;
        self.request = Some(rx);
        std::thread::spawn(move || {
            let social=notifications::client_for(&binding);
            let owns=||api.capability_auth().is_some_and(|a|Arc::ptr_eq(&a,&binding));
            let result = if owns() {
                job(&social, &api)
            } else {
                None
            };
            if owns(){let _ = tx.send(result);}
        });
    }

    fn poll(&mut self, api: &Api) {
        let Some(rx) = &self.request else { return };
        let response = match rx.try_recv() {
            Ok(reply) => reply,
            Err(mpsc::TryRecvError::Empty) => return,
            Err(mpsc::TryRecvError::Disconnected) => None,
        };
        self.request = None;
        let still_here = self.request_tab == self.tab;
        match response {
            None => self.status = L::get("ui.social.failed"),
            Some(Reply::Error(message)) => self.status = message,
            Some(Reply::Privacy(values)) => self.privacy=Some(values),
            Some(Reply::Lists(data)) => {
                self.activity.waiting(data.requests.as_ref().map(|r| r.incoming.len()),
                    data.teams.as_ref().map(|t| t.waiting.len()));
                if self.tab == Tab::Social && (data.friends.is_none() || data.requests.is_none() || data.teams.is_none()) {
                    self.status = L::get("ui.social.failed");
                }
                self.lists = Some(data);
                // The Players and teams page shows the privacy switches too (LoadSocialAsync loads all three)
                if self.tab == Tab::Social && self.privacy.is_none() {
                    self.start(api, Box::new(load_privacy));
                }
            }
            Some(Reply::Teams(data)) => self.teams = Some(data),
            Some(Reply::Players(data)) => self.people = Some(data),
            Some(Reply::Members(id, players)) => {
                if let Some(data) = self.lists.as_mut() { data.members.insert(id, players); }
            }
            Some(Reply::TeamCreated(name, description)) => {
                if self.team_name.trim() == name && self.team_description.trim() == description {
                    self.team_name.clear();
                    self.team_description.clear();
                }
                self.status = L::get_args("ui.social.team_made", &[name.into()]);
                self.reload_lists(api);
            }
            Some(Reply::Player(profile)) => {
                if still_here { self.player = Some(profile); }
            }
            Some(Reply::Chat(chat)) => {
                if !still_here { return; }
                let id = chat.id;
                let mark = id > 0 && chat.messages.as_ref().is_some_and(|m| !m.is_empty());
                self.select_chat(chat);
                self.next_poll = Some(Instant::now() + Duration::from_secs(8));
                // Read receipts belong to the visible conversation, never one fetched on a hidden tab.
                if let Some(auth) = api.capability_auth().filter(|_| mark) {
                    self.start(api, Box::new(move |_, a| Some(Reply::Read(id, a.mark_read_for_profile(&auth, id)))));
                }
            }
            Some(Reply::Read(id, confirmed)) => {
                if confirmed {
                    self.activity.read(id);
                    if let Some(rows) = self.lists.as_mut().and_then(|l| l.conversations.as_mut()) {
                        if let Some(c) = rows.iter_mut().find(|c| c.id == id) { c.unread = 0; }
                    }
                }
            }
            Some(Reply::Sent { id, text, sent }) => {
                if let Some(chat) = &mut self.chat {
                    if id > 0 { chat.id = id; }
                    if sent {
                        if self.draft == text { self.draft.clear(); }
                        self.activity.reload_lists();
                        if still_here {
                            let load = chat.reload();
                            self.start(api, load);
                        }
                    } else {
                        self.status = L::get_args("ui.chat.send_failed", &[L::get("ui.chat.not_sent").into()]);
                    }
                }
            }
            Some(Reply::TeamVoice(id, name)) => {
                if !still_here { return; }
                self.team_voice = Some((id, name));
                self.tab = Tab::Voice;
            }
            Some(Reply::Changed(message)) => {
                self.status = message;
                self.player = None;
                self.people = None;
                self.teams = None;
                self.reload_lists(api);
            }
        }
    }

    /// DASH TAB 5: the leaderboards.
    pub fn leaderboard_page(&mut self, ui: &mut egui::Ui, api: &Api) {
        self.board.ui(ui, api);
    }
    /// DASH TAB 10: the quiz.
    pub fn quiz_page(&mut self, ui: &mut egui::Ui, api: &Api) {
        self.quiz.ui(ui, api);
    }
    pub fn hide_gallery(&mut self){ self.gallery.hide(); }

    /// The dashboard owns the embedded PaintBooth window. It consumes this once,
    /// after the gallery has finished fetching a verified public project.
    pub(crate) fn take_paint_livery(&mut self) -> Option<crate::paint::SharedLivery> {
        self.gallery.open_in_paint.take()
    }

    pub(crate) fn review_paint(&mut self, draft: crate::paint::PaintDraft, api: &Arc<PitCrewApiClient>) {
        if self.gallery.review_paint(draft, api) {
            self.tab = Tab::Gallery;
            self.status.clear();
            self.confirmation = None;
            self.player = None;
        }
    }

    pub(crate) fn set_paint_car(&mut self, car: Option<(&str, &str)>) {
        if self.gallery.paint_car.as_ref().map(|(game, id)| (game.as_str(), id.as_str())) != car {
            self.gallery.paint_car = car.map(|(game, id)| (game.to_owned(), id.to_owned()));
            self.gallery.open_project = None;
        }
    }

    pub(crate) fn take_paint_project(&mut self) -> Option<crate::paint::PaintProject> {
        self.gallery.open_project.take()
    }

    /// The waiting friend and team requests: the red count on "Players and teams".
    fn waiting(&self) -> usize {
        self.activity.waiting_count()
    }

    /// The whole Community page: the sub-tab bar, then the chosen sub-tab.
    pub fn ui(&mut self, ui: &mut egui::Ui, api: &Api, voice: &mut crate::voice::Voice, store: &pitcrew_services::storage::LocalTelemetryStore) {
        let logged_in = api.is_logged_in();
        if logged_in && !(self.tab == Tab::Gallery && self.gallery.reviewing()) {
            self.poll(api);
            if !self.attempted {
                self.attempted = true;
                self.reload_lists(api);
            }
        }
        if self.request.is_some() {
            ui.ctx().request_repaint_after(Duration::from_millis(100));
        }

        // SUB-TAB HEADER BAR (Margin 15,10,15,0): the tabs on the left, 🔄 on the right
        let mut refresh = false;
        let mut chosen = None;
        egui::Frame::new().inner_margin(egui::Margin { left: 15, right: 15, top: 10, bottom: 0 }).show(ui, |ui| {
            ui.horizontal(|ui| {
                let captions: Vec<(String, usize)> = TABS
                    .iter()
                    .map(|(tab, key)| (L::get(key), if *tab == Tab::Social { self.waiting() } else { 0 }))
                    .collect();
                let selected = TABS.iter().position(|(t, _)| *t == self.tab).unwrap_or(0);
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    refresh = style::button_colored(ui, "🔄", 12., egui::Color32::TRANSPARENT, style::white(0x80), (8., 4.), true)
                        .on_hover_text(L::get("x.refresh"))
                        .clicked();
                    ui.with_layout(egui::Layout::left_to_right(egui::Align::Center), |ui| {
                        chosen = style::sub_tabs(ui, &captions, selected);
                    });
                });
            });
        });
        if let Some(i) = chosen {
            let tab = TABS[i].0;
            if self.tab == Tab::Gallery && tab != Tab::Gallery {
                self.gallery.hide();
            }
            if tab != self.tab {
                self.status.clear();
                self.confirmation = None;
                // ChatSubTab_Click loads what the sub-tab shows each time it is opened
                if tab == Tab::Social {
                    // The privacy switches are read again after the lists (poll)
                    self.privacy = None;
                    self.people = None;
                    self.teams = None;
                }
                if logged_in && matches!(tab, Tab::Social | Tab::Text) {
                    self.activity.reopen(self.chat.as_ref().filter(|_| tab == Tab::Text).map(|c| c.id));
                }
                match tab {
                    Tab::Forum => self.forum.reload(),
                    Tab::Paddock => { self.paddock.reload(); self.drivers = Default::default(); }
                    Tab::Voice => voice.reload(),
                    _ => {}
                }
            }
            self.tab = tab;
        }
        if refresh {
            self.status.clear();
            match self.tab {
                Tab::Paddock => { self.paddock.reload(); self.drivers = Default::default(); }
                Tab::Forum => self.forum.reload(),
                Tab::Gallery => self.gallery.refresh(),
                Tab::Voice => voice.reload(),
                Tab::Text | Tab::Social => {}
            }
            if logged_in && matches!(self.tab, Tab::Text | Tab::Social | Tab::Voice) {
                if self.tab == Tab::Social { self.privacy = None; }
                self.activity.reopen(self.chat.as_ref().filter(|_| self.tab == Tab::Text).map(|c| c.id));
            }
        }

        let mut action: Option<Request> = None;
        match self.tab {
            Tab::Paddock => {
                page(ui, 8, |ui| {
                    egui::ScrollArea::vertical().id_salt("paddock-scroll").auto_shrink([false, false]).show(ui, |ui| {
                        self.paddock.ui(ui, api, store);
                        if logged_in {
                            ui.add_space(8.);
                            self.drivers.ui(ui, api, self.paddock.search());
                        }
                    });
                });
            }
            Tab::Text => {
                if !logged_in {
                    page(ui, 8, |ui| {
                        style::label(ui, L::get("ui.voice.login_first"), 11., style::white(0x60));
                    });
                } else {
                    self.text_page(ui, api, &mut action);
                }
            }
            Tab::Voice => {
                if let Some((id, name)) = self.team_voice.take() {
                    voice.join_team_channel(id, name);
                }
                let online = self.lists.as_ref().and_then(|l| l.online.clone());
                voice.ui(ui, api, online.as_deref(), store);
            }
            Tab::Forum => {
                page(ui, 10, |ui| {
                    egui::ScrollArea::vertical().id_salt("forum-scroll").auto_shrink([false, false]).show(ui, |ui| {
                        ui.set_max_width(900.);
                        self.forum.ui(ui, api)
                    });
                });
            }
            Tab::Social => {
                page(ui, 8, |ui| {
                    if !logged_in {
                        style::label(ui, L::get("ui.social.login_first"), 10., style::TEAL);
                    } else {
                        self.social_page(ui, api, &mut action);
                    }
                });
            }
            Tab::Gallery => {
                page(ui, 8, |ui| self.gallery.ui(ui, api));
            }
        }

        // The C# asks Yes/No in a message box before removing or leaving
        if let Some((question, _)) = &self.confirmation {
            let mut accept = false;
            let mut cancel = false;
            egui::Window::new("PitCrew")
                .id(egui::Id::new("community-confirm"))
                .collapsible(false)
                .resizable(false)
                .anchor(egui::Align2::CENTER_CENTER, egui::Vec2::ZERO)
                .show(ui.ctx(), |ui| {
                    style::label(ui, question.clone(), 12., egui::Color32::WHITE);
                    ui.add_space(8.);
                    ui.horizontal(|ui| {
                        accept = ui.add_enabled_ui(self.request.is_none(), |ui| {
                            style::small(ui, L::get("ui.social.accept"), true).clicked()
                        }).inner;
                        cancel = style::small(ui, L::get("x.cancel"), false).clicked();
                    });
                });
            if accept {
                if let Some((_, job)) = self.confirmation.take() {
                    action = Some(job);
                }
            } else if cancel {
                self.confirmation = None;
            }
        }
        let busy = self.request.is_some();
        if let Some(card) = &self.player {
            if card.current(api) {
                let (open, chosen) = card.show(ui.ctx(), !busy);
                if chosen.is_some() {
                    action = chosen;
                }
                if !open || action.is_some() {
                    self.player = None;
                }
            } else {
                self.player = None;
            }
        }
        if let Some(job) = action {
            if self.request.is_none() {
                self.status.clear();
                self.start(api, job);
            }
        }
    }
}

/// A sub-tab's content area: Margin 15,top,15,15.
fn page<R>(ui: &mut egui::Ui, top: i8, add: impl FnOnce(&mut egui::Ui) -> R) -> R {
    egui::Frame::new()
        .inner_margin(egui::Margin { left: 15, right: 15, top, bottom: 15 })
        .show(ui, add)
        .inner
}
