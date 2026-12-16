//! Rooms and microphone controls for the currently active desktop account.
//!
//! Laid out as the C# Community > Voice sub-tab (MainWindow.xaml "SUB-TAB: VOICE"): on the left the voice channels with
//! New, the quick switch to the team room, the players online and the channel list; on the right the room you are in
//! with its people and the microphone controls, or "click a channel" when you are in none.
mod connect;
pub(crate) mod race;
mod controls;
use crate::community::style::{self, white, RED, TEAL};
use crate::community::Online;
use connect::{Approved, Opening};
use eframe::egui::{self, Color32, CornerRadius, Margin};
use pitcrew_services::storage::LocalTelemetryStore;
use pitcrew_services::{
    api::{PitCrewApiClient, SetupCapabilityAuth},
    phrases::L,
};
use pitcrew_voice::{
    allowed_server,
    notifications::{Notice, Notices, Watcher},
    Room, Session,
};
use std::collections::BTreeSet;
use std::sync::{mpsc, Arc, Weak};
use std::time::Duration;

struct Channel {
    id: i32,
    name: String,
    locked: bool,
    unlocked: bool,
    race: bool,
    participants: i64,
}

/// The microphone as the mode list next to the mute button says it (VoiceSubAudioMode).
#[derive(Clone, Copy, PartialEq, Eq, Default)]
enum MicMode {
    Mute,
    #[default]
    PushToTalk,
    OpenMic,
}

/// What the room dialog asks (ShowRoomDialog): a new channel, the team room, or the password of a locked room.
#[derive(Clone)]
enum Ask {
    New,
    Team,
    Locked(i32, String),
}
struct Dialog {
    ask: Ask,
    name: String,
    password: String,
    problem: Option<String>,
}

/// The server's minimum (routes/voice_routes.py MIN_ROOM_PASSWORD), checked here first.
const MIN_ROOM_PASSWORD: usize = 4;

#[derive(Default)]
pub struct Voice {
    events: Notices,
    listener: Option<Watcher>,
    bound: Option<Weak<SetupCapabilityAuth>>,
    session: Option<Session>,
    next: Option<(Room, bool)>,
    channels: Vec<Channel>,
    loaded: bool,
    loading: Option<mpsc::Receiver<Option<Vec<Channel>>>>,
    dialog: Option<Dialog>,
    opening: Option<Opening>,
    approved: Option<Approved>,
    waiting: Option<Approved>,
    last_name: String,
    last_team: Option<(String, String)>,
    message: Option<&'static str>,
    mode: MicMode,
    ptt: bool,
    saved_mode: MicMode,
    muted: BTreeSet<i32>,
    target: Option<i32>,
    held: Option<i32>,
    held_team: Option<bool>,
    route_team: Option<bool>,
    blocked: bool,
    auto_race: bool,
    auto_room: Option<i32>,
}

impl Voice {
    pub fn take_notices(&self) -> Vec<Notice> {
        self.events.drain()
    }
    pub fn microphone_busy(&self) -> bool {
        self.session.as_ref().is_some_and(|s| s.speaking())
    }
    pub fn switching(&self) -> bool {
        self.blocked
    }
    pub fn press_warning(&self) -> Option<&'static str> {
        self.message
    }

    pub fn update_route(&mut self, ctx: &egui::Context, route: usize) {
        let team = match route {
            0 => Some(false),
            1 => Some(true),
            _ => None,
        };
        if self.route_team != team && self.held.is_none() && !self.ptt {
            self.route_team = team;
            if let Some(team) = team {
                let target = self
                    .session
                    .as_ref()
                    .and_then(|s| s.status().channel(team).map(|c| c.id));
                if target != self.target {
                    self.target = target;
                    self.apply_mode();
                }
            }
        }
        if self.ptt && !ctx.input(|i| i.focused && i.pointer.primary_down()) {
            self.ptt = false;
            if self.mode == MicMode::PushToTalk && self.held.is_none() {
                if let Some(session) = &self.session {
                    let _ = session.microphone(false, true);
                }
            }
        }
    }

    pub fn has_channel(&self, team: bool) -> bool {
        self.session
            .as_ref()
            .is_some_and(|s| s.status().channel(team).is_some())
    }

    /// The first press chooses one audience. Neither a rejoin nor a changed
    /// button setting can redirect an ongoing press to another channel.
    pub fn routed_press(&mut self, on: bool, team: bool) -> bool {
        if self.blocked {
            return true;
        }
        if !on {
            self.held_team = None;
            if self.held.take().is_some() && self.mode == MicMode::PushToTalk && !self.ptt {
                if let Some(s) = &self.session {
                    let _ = s.microphone(false, true);
                }
            }
            return true;
        }
        let Some(session) = &self.session else {
            return false;
        };
        let status = session.status();
        let Some(room) = status.channel(team) else {
            return false;
        };
        if self.mode == MicMode::Mute {
            self.message = Some("ui.voice.ptt_while_muted");
            self.held_team = Some(team);
            return true;
        }
        if self.mode == MicMode::OpenMic {
            return true;
        }
        if self.held_team.is_none() {
            self.held_team = Some(team);
            self.held = Some(room.id);
        }
        if self.held == Some(room.id) && self.held_team == Some(team) {
            self.message = session.transmit(room.id, true, true).err();
            if self.message.is_some() {
                self.held = None;
            }
        }
        true
    }

    pub fn sync_account(
        &mut self,
        api: &Arc<PitCrewApiClient>,
        store: &LocalTelemetryStore,
        switching: bool,
    ) {
        if switching {
            if !self.blocked {
                *self = Self {
                    blocked: true,
                    ..Default::default()
                };
            }
            return;
        }
        self.blocked = false;
        let auth = api.capability_auth();
        let same = match (&self.bound, &auth) {
            (Some(old), Some(new)) => old.ptr_eq(&Arc::downgrade(new)),
            (None, None) => true,
            _ => false,
        };
        if !same || self.session.as_ref().is_some_and(|s| !s.owns(api)) {
            *self = Self {
                bound: auth.as_ref().map(Arc::downgrade),
                ..Default::default()
            };

            if auth.is_some() {
                self.restore(store);
            }
        }
        self.connect(api, store);
        if let Some(rx) = &self.loading {
            match rx.try_recv() {
                Ok(Some(channels)) => {
                    self.channels = channels;
                    self.loading = None;
                }
                Ok(None) | Err(mpsc::TryRecvError::Disconnected) => {
                    self.loading = None;
                    self.message = Some("ui.voice.room_failed");
                }
                _ => {}
            }
        }
    }

    /// A team's own voice room (Players and teams > Voice): being a member is the key.
    pub fn join_team_channel(&mut self, id: i32, name: String) {
        self.join(
            Room::Channel {
                id,
                name,
                password: None,
            },
            true,
        );
    }

    /// Read the channel list again the next time the page is drawn.
    pub fn reload(&mut self) {
        self.loaded = false;
    }

    fn refresh(&mut self, api: Arc<PitCrewApiClient>) {
        self.loaded = true;
        let (send, receive) = mpsc::channel();
        self.loading = Some(receive);
        std::thread::spawn(move || {
            let flag = |v: &serde_json::Value| {
                v.as_bool() == Some(true) || v.as_i64().is_some_and(|n| n != 0)
            };
            let rooms = api.get_voice_channels().and_then(|v| {
                Some(
                    v.get("channels")?
                        .as_array()?
                        .iter()
                        .filter_map(|ch| {
                            Some(Channel {
                                id: i32::try_from(ch["id"].as_i64()?).ok()?,
                                name: ch["name"].as_str()?.into(),
                                locked: flag(&ch["has_password"]),
                                unlocked: flag(&ch["unlocked"]),
                                race: ch["channel_type"].as_str() == Some("race"),
                                participants: ch["participant_count"].as_i64().unwrap_or(0),
                            })
                        })
                        .collect(),
                )
            });
            let _ = send.send(rooms);
        });
    }

    /// The microphone follows the chosen mode: open mic on, mute and push-to-talk off until the key or button is held.
    fn apply_mode(&mut self) {
        let Some(session) = &self.session else { return };
        if !session.status().joined {
            return;
        }
        self.ptt = false;
        let open = self.mode == MicMode::OpenMic && self.target.is_some();
        self.message = session
            .transmit(self.target.unwrap_or_default(), open, false)
            .err();
    }

    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        api: &Arc<PitCrewApiClient>,
        online: Option<&[Online]>,
        store: &LocalTelemetryStore,
    ) {
        let logged_in = api.is_logged_in() && !self.blocked;
        let reachable = allowed_server(api);
        if logged_in && reachable && !self.loaded && self.loading.is_none() {
            self.refresh(api.clone());
        }
        let status = self.session.as_ref().map(|s| s.status());
        let joined = status.as_ref().is_some_and(|s| s.joined);

        egui::Frame::new()
            .inner_margin(Margin {
                left: 15,
                right: 15,
                top: 8,
                bottom: 15,
            })
            .show(ui, |ui| {
                let height = style::page_height(ui, 240.);
                ui.horizontal_top(|ui| {
                    ui.spacing_mut().item_spacing.x = 0.;
                    // LEFT: the voice channels (Width 220, #10FFFFFF)
                    egui::Frame::new()
                        .fill(white(0x10))
                        .corner_radius(CornerRadius {
                            nw: 8,
                            sw: 8,
                            ne: 0,
                            se: 0,
                        })
                        .show(ui, |ui| {
                            ui.set_width(220.);
                            ui.set_height(height);
                            ui.vertical(|ui| {
                                ui.spacing_mut().item_spacing.y = 0.;
                                self.channel_column(ui, api, online, logged_in, reachable);
                            });
                        });
                    // RIGHT: the room, or "click a channel"
                    let width = ui.available_width();
                    egui::Frame::new()
                        .fill(white(0x08))
                        .corner_radius(CornerRadius {
                            nw: 0,
                            sw: 0,
                            ne: 8,
                            se: 8,
                        })
                        .inner_margin(Margin::same(12))
                        .show(ui, |ui| {
                            ui.set_width(width - 24.);
                            ui.set_height(height - 24.);
                            if joined {
                                self.room_panel(ui, status.as_ref().unwrap(), store);
                            } else {
                                self.idle_panel(ui, status.as_ref(), logged_in, reachable);
                            }
                        });
                });
            });
        self.dialog_window(ui.ctx());
        if self.loading.is_some()
            || self.next.is_some()
            || self.opening.is_some()
            || self.approved.is_some()
            || self.session.is_some()
        {
            ui.ctx()
                .request_repaint_after(Duration::from_millis(if self.ptt { 50 } else { 200 }));
        }
    }

    fn channel_column(
        &mut self,
        ui: &mut egui::Ui,
        api: &Arc<PitCrewApiClient>,
        online: Option<&[Online]>,
        logged_in: bool,
        reachable: bool,
    ) {
        // Header: VOICE CHANNELS and New, on #18E63946
        egui::Frame::new()
            .fill(style::alpha(RED, 0x18))
            .corner_radius(CornerRadius {
                nw: 8,
                ne: 0,
                sw: 0,
                se: 0,
            })
            .inner_margin(Margin::symmetric(8, 6))
            .show(ui, |ui| {
                ui.set_width(204.);
                ui.horizontal(|ui| {
                    style::bold(ui, L::get("x.voice_channels"), 9., RED);
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if style::button(ui, L::get("x.new"), 9., style::alpha(RED, 0x30), (6., 2.))
                            .clicked()
                        {
                            if logged_in {
                                self.dialog = Some(Dialog {
                                    ask: Ask::New,
                                    name: String::new(),
                                    password: String::new(),
                                    problem: None,
                                });
                            } else {
                                self.message = Some("ui.voice.login_first");
                            }
                        }
                    });
                });
            });
        // Quick switch: into the team room, or out of it again; the pencil chooses another team room
        egui::Frame::new()
            .inner_margin(Margin {
                left: 6,
                right: 6,
                top: 6,
                bottom: 0,
            })
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 4.;
                    let status = self.session.as_ref().map(Session::status);
                    let team = status.as_ref().and_then(|s| s.channel(true));
                    let in_team = team.is_some();
                    let (caption, tip) = if in_team {
                        (
                            L::get("ui.voice.leave_team_room"),
                            L::get("ui.voice.leave_team_room_tip"),
                        )
                    } else {
                        let caption = if self.last_name.is_empty() {
                            L::get("ui.voice.switch_to_team")
                        } else {
                            L::get_args(
                                "ui.voice.switch_to_team_named",
                                &[self.last_name.clone().into()],
                            )
                        };
                        (caption, L::get("ui.voice.switch_to_team_tip"))
                    };
                    let switch_width = 208. - 30.;
                    let switch = ui.scope(|ui| {
                        ui.spacing_mut().button_padding = egui::vec2(8., 5.);
                        ui.add_sized(
                            [switch_width, 24.],
                            egui::Button::new(style::text(caption, 10., Color32::WHITE).strong())
                                .fill(style::alpha(TEAL, 0x30))
                                .stroke(egui::Stroke::NONE)
                                .corner_radius(3),
                        )
                    });
                    if switch
                        .inner
                        .on_hover_text(tip)
                        .on_hover_cursor(egui::CursorIcon::PointingHand)
                        .clicked()
                    {
                        if !logged_in {
                            self.message = Some("ui.voice.login_first");
                        } else if let Some(room) = team {
                            self.leave(room.id);
                            if !status.as_ref().is_some_and(|s| s.channel(false).is_some()) {
                                self.join(Room::Public, false);
                            }
                        } else if let Some((name, password)) = self.last_team.clone() {
                            self.join(Room::Team { name, password }, true);
                        } else {
                            self.dialog = Some(Dialog {
                                ask: Ask::Team,
                                name: self.last_name.clone(),
                                password: String::new(),
                                problem: None,
                            });
                        }
                    }
                    if style::button(ui, "✎", 11., white(0x20), (8., 4.))
                        .on_hover_text(L::get("x.voice_team_room_change"))
                        .clicked()
                    {
                        if logged_in {
                            let name = self.last_name.clone();
                            self.dialog = Some(Dialog {
                                ask: Ask::Team,
                                name,
                                password: String::new(),
                                problem: None,
                            });
                        } else {
                            self.message = Some("ui.voice.login_first");
                        }
                    }
                });
            });
        // Online players
        egui::Frame::new()
            .inner_margin(Margin {
                left: 8,
                right: 8,
                top: 8,
                bottom: 2,
            })
            .show(ui, |ui| {
                style::bold(ui, L::get("x.online_players"), 8., TEAL);
            });
        egui::ScrollArea::vertical()
            .id_salt("voice-online")
            .max_height(80.)
            .show(ui, |ui| {
                ui.set_width(220.);
                let line = |ui: &mut egui::Ui, text: String, color: Color32| {
                    egui::Frame::new()
                        .inner_margin(Margin::symmetric(8, 2))
                        .show(ui, |ui| style::label(ui, text, 9., color));
                };
                match online {
                    None => line(ui, L::get("x.loading"), white(0x60)),
                    Some(users) if users.is_empty() => {
                        line(ui, L::get("ui.chat.nobody_online"), white(0x60))
                    }
                    Some(users) => {
                        for u in users {
                            line(
                                ui,
                                format!("{} {}", if u.app { "🎮" } else { "🌐" }, u.name),
                                white(0xAA),
                            );
                        }
                    }
                }
            });
        // The channel list
        ui.add_space(4.);
        egui::ScrollArea::vertical()
            .id_salt("voice-channels")
            .auto_shrink([false, false])
            .show(ui, |ui| {
                ui.set_width(220.);
                let note = |ui: &mut egui::Ui, text: String| {
                    egui::Frame::new()
                        .inner_margin(Margin::symmetric(8, 4))
                        .show(ui, |ui| style::label(ui, text, 10., white(0x60)));
                };
                if !logged_in {
                    note(ui, L::get("ui.voice.login_first"));
                    return;
                }
                if !reachable {
                    note(ui, L::get("ui.voice.server_unreachable"));
                    return;
                }
                if self.loading.is_some() && self.channels.is_empty() {
                    note(ui, L::get("x.loading_channels"));
                    return;
                }
                if self.channels.is_empty() {
                    note(ui, L::get("ui.voice.no_channels"));
                    return;
                }
                let current = self.session.as_ref().map(Session::status);
                let mut choice = None;
                for channel in &self.channels {
                    let icon = if channel.locked {
                        "🔒"
                    } else if channel.race {
                        "🏁"
                    } else {
                        "🔊"
                    };
                    let here = current
                        .as_ref()
                        .is_some_and(|s| s.rooms.contains_key(&channel.id));
                    let fill = if here {
                        style::alpha(TEAL, 0x30)
                    } else {
                        Color32::TRANSPARENT
                    };
                    egui::Frame::new()
                        .inner_margin(Margin::symmetric(4, 2))
                        .show(ui, |ui| {
                            let row = style::list_button(
                                ui,
                                format!("{icon} {} ({})", channel.name, channel.participants),
                                11.,
                                fill,
                                (10, 6),
                            );
                            let row = if channel.locked {
                                row.on_hover_text(L::get("ui.voice.locked_tip"))
                            } else {
                                row
                            };
                            if row.clicked() {
                                choice = Some((
                                    channel.id,
                                    channel.name.clone(),
                                    channel.locked,
                                    channel.unlocked,
                                ));
                            }
                        });
                }
                if let Some((id, name, locked, unlocked)) = choice {
                    if locked && !unlocked {
                        self.dialog = Some(Dialog {
                            ask: Ask::Locked(id, name.clone()),
                            name,
                            password: String::new(),
                            problem: None,
                        });
                    } else {
                        self.join(
                            Room::Channel {
                                id,
                                name,
                                password: None,
                            },
                            locked,
                        );
                    }
                }
            });
        let _ = api;
    }

    /// VoiceNotConnectedPanel: 🎤, "click a channel to connect", and what happened last.
    fn idle_panel(
        &self,
        ui: &mut egui::Ui,
        status: Option<&pitcrew_voice::Status>,
        logged_in: bool,
        reachable: bool,
    ) {
        let note = if !logged_in {
            Some(L::get("ui.voice.login_first"))
        } else if !reachable {
            Some(L::get("ui.voice.server_unreachable"))
        } else if self.opening.is_some() || self.approved.is_some() {
            Some(L::get("ui.voice.joining_channel"))
        } else if let Some(s) = status {
            Some(L::get(s.message))
        } else {
            self.message.map(L::get)
        };
        ui.add_space((ui.available_height() / 2. - 60.).max(0.));
        ui.vertical_centered(|ui| {
            style::label(ui, "🎤", 36., white(0x30));
            ui.add_space(8.);
            style::label(ui, L::get("x.click_a_channel_to_connect"), 11., white(0x50));
            if let Some(text) = note {
                ui.add_space(12.);
                ui.scope(|ui| {
                    ui.set_max_width(250.);
                    style::label(ui, text, 10., style::alpha(RED, 0x80));
                });
            }
        });
    }

    /// VoiceConnectedPanel: the room and Leave, the people in it, the push-to-talk light and the microphone controls.
    fn room_panel(
        &mut self,
        ui: &mut egui::Ui,
        status: &pitcrew_voice::Status,
        store: &LocalTelemetryStore,
    ) {
        let mut leave = None;
        let mut target = self.target;
        style::card(style::alpha(RED, 0x18), 6, 10, 6).show(ui, |ui| {
            ui.set_width(ui.available_width());
            for room in status.rooms.values() {
                ui.horizontal_wrapped(|ui| {
                    let icon = if room.team { "🔒" } else { "🏁" };
                    if ui
                        .selectable_label(target == Some(room.id), format!("{icon} {}", room.name))
                        .on_hover_text(L::get(if room.team {
                            "ui.talk_route.team_hint"
                        } else {
                            "ui.talk_route.room_hint"
                        }))
                        .clicked()
                    {
                        target = Some(room.id);
                    }
                    let n = status.users.values().filter(|u| u.in_room(room.id)).count() + 1;
                    style::label(
                        ui,
                        L::get_args("ui.voice.participants", &[n.into()]),
                        10.,
                        white(0x80),
                    );
                    if style::button(ui, L::get("x.leave"), 10., RED, (10., 4.)).clicked() {
                        leave = Some(room.id);
                    }
                });
            }
        });
        if let Some(id) = leave {
            self.leave(id);
            return;
        }
        if target != self.target && self.held.is_none() {
            self.target = target;
            self.apply_mode();
        }
        ui.add_space(8.);
        let height = (ui.available_height() - 136.).max(40.);
        style::card(white(0x10), 6, 8, 8).show(ui, |ui| {
            ui.set_width(ui.available_width());
            egui::ScrollArea::vertical()
                .id_salt("voice-peers")
                .max_height(height)
                .min_scrolled_height(height)
                .auto_shrink([false, false])
                .show(ui, |ui| {
                    if status.users.is_empty() {
                        style::label(
                            ui,
                            L::get("x.nobody_else_in_this_channel"),
                            10.,
                            white(0x50),
                        );
                    }
                    for (&id, user) in &status.users {
                        let muted = self.muted.contains(&id);
                        let icon = if user.muted {
                            "🔇"
                        } else if user.talking {
                            "🎤"
                        } else {
                            "🔊"
                        };
                        let rooms = status
                            .rooms
                            .values()
                            .filter(|c| user.in_room(c.id))
                            .map(|c| if c.team { "🔒" } else { "🏁" })
                            .collect::<String>();
                        ui.horizontal_wrapped(|ui| {
                            let key = if muted {
                                "ui.voice.unmute_player_tip"
                            } else {
                                "ui.voice.mute_player_tip"
                            };
                            if style::button(
                                ui,
                                if muted { "🔇" } else { "🔊" },
                                12.,
                                white(0x24),
                                (6., 3.),
                            )
                            .on_hover_text(L::get_args(key, &[user.name.clone().into()]))
                            .clicked()
                            {
                                self.mute_peer(store, id, !muted);
                            }
                            style::label(
                                ui,
                                format!("{rooms} {icon} {}", user.name),
                                11.,
                                if muted {
                                    white(0x80)
                                } else if user.talking {
                                    TEAL
                                } else {
                                    Color32::WHITE
                                },
                            );
                        });
                    }
                    if status.output_failed {
                        style::label(ui, format!("⚠ {}", L::get("x.speaker")), 10., style::ERROR);
                    }
                });
        });
        ui.add_space(8.);
        self.audio_controls(ui, store);
        if self.mode == MicMode::PushToTalk {
            let response = ui
                .add_enabled_ui(self.target.is_some() && self.held.is_none(), |ui| {
                    style::button(
                        ui,
                        L::get("x.push_to_talk"),
                        10.,
                        style::alpha(TEAL, 0x30),
                        (10., 4.),
                    )
                })
                .inner;
            let held = response.is_pointer_button_down_on() && ui.input(|i| i.focused);
            if self.held.is_none() && (held || self.ptt) {
                if let (Some(s), Some(target)) = (&self.session, self.target) {
                    self.message = s.transmit(target, held, true).err();
                }
            }
            self.ptt = held;
        }
        if self.microphone_busy() {
            let audience = self
                .held
                .or(self.target)
                .and_then(|id| status.rooms.get(&id));
            if let Some(room) = audience {
                style::label(
                    ui,
                    format!("{} · {}", self.mode.caption(), room.name),
                    11.,
                    TEAL,
                );
            }
        }
        if self.opening.is_some() || self.waiting.is_some() {
            ui.spinner();
        }
    }

    /// ShowRoomDialog: the room's name (for a new channel or a team room) and a password, hidden as typed.
    fn dialog_window(&mut self, ctx: &egui::Context) {
        let Some(dialog) = self.dialog.as_mut() else {
            return;
        };
        let (title, text, ok_key, ask_name, required) = match &dialog.ask {
            Ask::New => (
                L::get("ui.voice.new_channel_title"),
                L::get("ui.voice.new_channel_text"),
                "ui.voice.new_channel_create",
                true,
                false,
            ),
            Ask::Team => (
                L::get("ui.voice.team_room_title"),
                L::get("ui.voice.team_room_text"),
                "ui.voice.team_room_join",
                true,
                true,
            ),
            Ask::Locked(_, name) => (
                L::get_args("ui.voice.locked_title", &[name.clone().into()]),
                L::get("ui.voice.locked_text"),
                "ui.voice.team_room_join",
                false,
                true,
            ),
        };
        let mut ok = false;
        let mut cancel = false;
        egui::Window::new("PitCrew")
            .id(egui::Id::new("voice-room-dialog"))
            .collapsible(false)
            .resizable(false)
            .fixed_size([404., 0.])
            .anchor(egui::Align2::CENTER_CENTER, egui::Vec2::ZERO)
            .frame(
                egui::Frame::window(&ctx.style())
                    .fill(Color32::from_rgb(0x14, 0x18, 0x22))
                    .inner_margin(Margin::same(18)),
            )
            .title_bar(false)
            .show(ctx, |ui| {
                let label = Color32::from_rgb(0xC8, 0xCC, 0xD4);
                style::bold(ui, title, 15., Color32::WHITE);
                ui.add_space(8.);
                style::label(ui, text, 12., label);
                ui.add_space(12.);
                if ask_name {
                    style::label(ui, L::get("ui.voice.room_name"), 11., label);
                    ui.add_space(3.);
                    style::field(
                        ui,
                        egui::TextEdit::singleline(&mut dialog.name)
                            .char_limit(100)
                            .desired_width(f32::INFINITY),
                        white(0x30),
                    );
                    ui.add_space(10.);
                }
                style::label(
                    ui,
                    L::get(if required {
                        "ui.voice.room_password"
                    } else {
                        "ui.voice.room_password_optional"
                    }),
                    11.,
                    label,
                );
                ui.add_space(3.);
                let field = style::field(
                    ui,
                    egui::TextEdit::singleline(&mut dialog.password)
                        .password(true)
                        .id(crate::desktop::vr_password_id(ui))
                        .char_limit(128)
                        .desired_width(f32::INFINITY),
                    white(0x30),
                );
                let enter = field.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
                if let Some(problem) = &dialog.problem {
                    ui.add_space(6.);
                    style::label(ui, problem.clone(), 12., RED);
                }
                ui.add_space(14.);
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ok = style::button(ui, L::get(ok_key), 12., RED, (14., 5.)).clicked() || enter;
                    ui.add_space(8.);
                    cancel = style::button(
                        ui,
                        L::get("ui.voice.new_channel_cancel"),
                        12.,
                        white(0x40),
                        (14., 5.),
                    )
                    .clicked();
                });
            });
        if cancel || ctx.input(|i| i.key_pressed(egui::Key::Escape)) {
            self.dialog = None;
            return;
        }
        if !ok {
            return;
        }
        let name = dialog.name.trim().to_owned();
        let password = dialog.password.clone();
        if ask_name && name.is_empty() {
            return;
        }
        if (required || !password.is_empty()) && password.trim().chars().count() < MIN_ROOM_PASSWORD
        {
            dialog.problem = Some(L::get_args(
                "ui.voice.password_too_short",
                &[(MIN_ROOM_PASSWORD as i32).into()],
            ));
            return;
        }
        let ask = dialog.ask.clone();
        self.dialog = None;
        match ask {
            Ask::New if password.is_empty() => self.join(
                Room::Create {
                    name,
                    password: None,
                },
                false,
            ),
            Ask::New | Ask::Team => {
                self.join(Room::Team { name, password }, true);
            }
            Ask::Locked(id, room) => {
                self.join(
                    Room::Channel {
                        id,
                        name: room,
                        password: Some(password),
                    },
                    true,
                );
            }
        }
    }
}
