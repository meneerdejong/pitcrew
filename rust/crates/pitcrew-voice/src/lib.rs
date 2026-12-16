//! PitCrew peer-to-peer voice. The account and its current confirmed room own the media devices.
mod audio;
mod media;
pub mod notifications;
mod room;
mod socket;

use audio::Frame;
use pitcrew_services::api::{IceServer, PitCrewApiClient, RoomAccess, SetupCapabilityAuth};
use pitcrew_services::audio::device::Device;
use serde_json::Value;
use std::collections::BTreeMap;
use std::sync::{Arc, Mutex};
use tokio::sync::{mpsc, watch};

pub enum Room {
    Public,
    Team {
        name: String,
        password: String,
    },
    Channel {
        id: i32,
        name: String,
        password: Option<String>,
    },
    Create {
        name: String,
        password: Option<String>,
    },
}

/// A server-authorized destination. Only the matching user_joined acknowledgement
/// makes its channel eligible to receive audio.
#[derive(Clone, Debug)]
pub struct Channel {
    pub id: i32,
    pub name: String,
    pub team: bool,
}

enum Change {
    Join(Channel),
    Leave(i32),
}

#[derive(Default, Clone)]
pub struct Participant {
    pub name: String,
    pub muted: bool,
    pub talking: bool,
    channels: BTreeMap<i32, (bool, bool)>,
}
impl Participant {
    pub fn in_room(&self, id: i32) -> bool {
        self.channels.contains_key(&id)
    }
    fn update(&mut self, channel: i32, muted: bool, talking: bool) {
        self.channels.insert(channel, (muted, talking));
        self.refresh();
    }
    fn refresh(&mut self) {
        self.muted = self.channels.values().all(|&(m, _)| m);
        self.talking = self.channels.values().any(|&(m, t)| t && !m);
    }
}

#[derive(Clone)]
pub struct Status {
    pub message: &'static str,
    pub room: String,
    pub rooms: BTreeMap<i32, Channel>,
    pub joined: bool,
    pub finished: bool,
    pub output_failed: bool,
    pub users: BTreeMap<i32, Participant>,
}

impl Default for Status {
    fn default() -> Self {
        Self {
            message: "ui.voice.connecting",
            room: String::new(),
            rooms: BTreeMap::new(),
            joined: false,
            finished: false,
            output_failed: false,
            users: BTreeMap::new(),
        }
    }
}

impl Status {
    pub fn channel(&self, team: bool) -> Option<&Channel> {
        self.rooms.values().find(|room| room.team == team)
    }
    fn recipients(&self, target: i32) -> Vec<i32> {
        if !self.rooms.contains_key(&target) {
            return Vec::new();
        }
        self.users
            .iter()
            .filter_map(|(&id, p)| p.in_room(target).then_some(id))
            .collect()
    }
    fn remove_peer(&mut self, user: i32, room: i32) -> bool {
        let Some(p) = self.users.get_mut(&user) else {
            return false;
        };
        p.channels.remove(&room);
        p.refresh();
        if p.channels.is_empty() {
            self.users.remove(&user);
            return true;
        }
        false
    }
}

#[derive(Default)]
struct Gate {
    target: Option<i32>,
    device: Option<Device>,
    generation: u64,
    permitted: bool,
    ptt: bool,
    held_at: Option<std::time::Instant>,
}

impl Gate {
    fn stop(&mut self) {
        self.permitted = false;
        self.target = None;
        self.generation = self.generation.wrapping_add(1);
        self.device = None;
    }
}

struct Shared {
    mixer: audio::Mixer,
    notices: Option<notifications::Notices>,
    status: Mutex<Status>,
    mic: Mutex<Gate>,
}

impl Shared {
    fn reset(&self, message: &'static str) {
        self.mic.lock().unwrap().stop();
        let mut status = self.status.lock().unwrap();
        status.message = message;
        status.joined = false;
        status.users.clear();
        status.rooms.clear();
        status.output_failed = false;
    }
}

pub struct Session {
    api: Arc<PitCrewApiClient>,
    auth: Arc<SetupCapabilityAuth>,
    shared: Arc<Shared>,
    pcm: mpsc::Sender<(u64, Frame)>,
    changed: watch::Sender<u64>,
    rooms: mpsc::Sender<Change>,
    cancel: watch::Sender<bool>,
}

pub fn allowed_server(api: &PitCrewApiClient) -> bool {
    socket::endpoint(&api.base_url()).is_ok()
}

impl Session {
    pub fn start(api: Arc<PitCrewApiClient>, room: Room) -> Result<Self, &'static str> {
        Self::start_with_notifications(api, room, None)
    }

    pub fn start_with_notifications(
        api: Arc<PitCrewApiClient>,
        room: Room,
        notices: Option<notifications::Notices>,
    ) -> Result<Self, &'static str> {
        let team = matches!(
            room,
            Room::Team { .. }
                | Room::Channel {
                    password: Some(_),
                    ..
                }
        );
        Self::start_configured(api, room, notices, team, &[])
    }

    pub fn start_configured(
        api: Arc<PitCrewApiClient>,
        room: Room,
        notices: Option<notifications::Notices>,
        team: bool,
        muted: &[i32],
    ) -> Result<Self, &'static str> {
        let auth = api.capability_auth().ok_or("ui.voice.login_first")?;
        let url = socket::endpoint(&auth.base_url).map_err(|_| "ui.voice.server_unreachable")?;
        let mixer = audio::Mixer::default();
        for &user in muted {
            mixer.mute(user, true);
        }
        let shared = Arc::new(Shared {
            mixer,
            notices,
            status: Mutex::new(Status::default()),
            mic: Mutex::new(Gate::default()),
        });
        let (pcm, frames) = mpsc::channel(4);
        let (rooms, mut commands) = mpsc::channel(4);
        let (changed, mut switches) = watch::channel(0);
        let (cancel, mut stop) = watch::channel(false);
        let (client, own, state) = (api.clone(), auth.clone(), shared.clone());
        std::thread::Builder::new().name("PitCrew voice".into()).spawn(move || {
            let runtime = tokio::runtime::Builder::new_multi_thread().worker_threads(2).enable_all().build();
            let result = runtime.map_err(|_| "ui.voice.server_unreachable").and_then(|rt| rt.block_on(async {
                let api = client.clone();
                let prepared = tokio::task::spawn_blocking(move || {
                    let channel = room.resolve(&api, team)?;
                    Ok::<_, &'static str>((channel, ice_config(&api)))
                });
                let (first, ice) = tokio::select! {
                    _ = stop.changed() => return Ok(()),
                    result = prepared => result.map_err(|_| "ui.voice.room_failed")??,
                };
                if !client.capability_auth().is_some_and(|other| Arc::ptr_eq(&other, &own)) { return Ok(()) }
                state.status.lock().unwrap().room = first.name.clone();
                let mut desired = BTreeMap::from([(first.id, first)]);
                let mut frames = frames;
                let mut failures = 0;
                loop {
                    let attempt = room::run(&url, &client, &own, &mut desired, &mut commands, &ice, &state, &mut frames, &mut switches, &mut stop);
                    let end = attempt.await;
                    let was_joined = state.status.lock().unwrap().joined;
                    state.reset("ui.voice.connecting");
                    if let Some(bus)=&state.notices {bus.push(notifications::Notice::Disconnected);}
                    match end {
                        room::End::Stop => return Ok(()),
                        room::End::Refused(key) => return Err(key),
                        room::End::Revoked => {
                            client.invalidate_session(Some(&own.token));
                            return Err("ui.voice.rejected")
                        }
                        room::End::Lost => {}
                    }
                    if was_joined { failures = 0 }
                    failures += 1;
                    if failures >= 4 { return Err("ui.voice.server_unreachable") }
                    tokio::select! {
                        _ = stop.changed() => return Ok(()),
                        _ = tokio::time::sleep(std::time::Duration::from_secs(failures)) => {}
                    }
                }
            }));
            state.reset(result.err().unwrap_or("ui.voice.disconnected"));
            state.status.lock().unwrap().finished = true;
        }).map_err(|_| "ui.voice.server_unreachable")?;
        Ok(Self {
            api,
            auth,
            shared,
            pcm,
            changed,
            rooms,
            cancel,
        })
    }

    pub fn owns(&self, api: &Arc<PitCrewApiClient>) -> bool {
        Arc::ptr_eq(&self.api, api)
            && api
                .capability_auth()
                .is_some_and(|auth| Arc::ptr_eq(&self.auth, &auth))
    }

    pub fn status(&self) -> Status {
        self.shared.status.lock().unwrap().clone()
    }
    pub fn leaving(&self) -> bool {
        *self.cancel.borrow()
    }

    pub fn speaking(&self) -> bool {
        self.shared.mic.lock().unwrap().device.is_some()
    }

    pub fn join(&self, channel: Channel) -> Result<(), &'static str> {
        if channel.id <= 0 || !self.owns(&self.api) || *self.cancel.borrow() {
            return Err("ui.voice.not_connected");
        }
        let mut status = self.shared.status.lock().unwrap();
        if status
            .rooms
            .get(&channel.id)
            .is_some_and(|c| c.team == channel.team)
        {
            return Ok(());
        }
        status.message = "ui.voice.joining_channel";
        self.rooms
            .try_send(Change::Join(channel))
            .map_err(|_| "ui.voice.room_failed")
    }

    pub fn leave_channel(&self, channel: i32) -> Result<(), &'static str> {
        let mut gate = self.shared.mic.lock().unwrap();
        if gate.target == Some(channel) {
            gate.stop();
        }
        self.rooms
            .try_send(Change::Leave(channel))
            .map_err(|_| "ui.voice.room_failed")
    }

    pub fn mute_peer(&self, user: i32, muted: bool) {
        self.shared.mixer.mute(user, muted);
    }

    pub fn microphone(&self, on: bool, ptt: bool) -> Result<(), &'static str> {
        let status = self.status();
        let target = status
            .channel(false)
            .or_else(|| status.channel(true))
            .map_or(0, |c| c.id);
        self.transmit(target, on, ptt)
    }

    pub fn transmit(&self, channel: i32, on: bool, ptt: bool) -> Result<(), &'static str> {
        let mut gate = self.shared.mic.lock().unwrap();
        if on
            && (*self.cancel.borrow()
                || !gate.permitted
                || !self.owns(&self.api)
                || !self
                    .shared
                    .status
                    .lock()
                    .unwrap()
                    .rooms
                    .contains_key(&channel))
        {
            return Err("ui.voice.not_connected");
        }
        if on && ptt {
            gate.held_at = Some(std::time::Instant::now());
        }
        if on == gate.device.is_some() && (!on || (gate.target == Some(channel) && gate.ptt == ptt))
        {
            return Ok(());
        }
        // Switching rooms invalidates both buffered PCM and the encoder state.
        gate.device = None;
        gate.target = on.then_some(channel);
        gate.generation = gate.generation.wrapping_add(1);
        gate.device = if on {
            Some(
                audio::microphone(self.pcm.clone(), gate.generation)
                    .map_err(|_| "ui.voicelab.no_mic")?,
            )
        } else {
            None
        };
        gate.ptt = ptt;
        self.changed.send_replace(gate.generation);
        Ok(())
    }
}

impl Session {
    pub fn leave(&self) {
        self.shared.mic.lock().unwrap().stop();
        self.shared.mixer.clear();
        self.cancel.send_replace(true);
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        self.leave();
    }
}

impl Room {
    pub fn resolve(self, api: &PitCrewApiClient, team: bool) -> Result<Channel, &'static str> {
        let (id, name) = match self {
            Room::Channel { id, name, password } => {
                if let Some(password) = password {
                    access(api.unlock_voice_channel(id, &password))?;
                }
                (id, name)
            }
            Room::Create { name, password } => (
                api.create_voice_channel(&name, password.as_deref())
                    .0
                    .ok_or("ui.voice.new_channel_failed")?,
                name,
            ),
            room => {
                let result = match room {
                    Room::Team { name, password } => api.join_team_room(&name, &password),
                    _ => api.get_public_room(),
                };
                access(result.access)?;
                (
                    result.channel_id.ok_or("ui.voice.invalid_channel")?,
                    result.name.unwrap_or_default(),
                )
            }
        };
        if id <= 0 {
            return Err("ui.voice.invalid_channel");
        }
        Ok(Channel { id, name, team })
    }
}

fn ice_config(api: &PitCrewApiClient) -> Vec<IceServer> {
    // A localhost test server can explicitly request host candidates only.
    api.get_ice_config().unwrap_or_else(|| {
        [
            "stun:stun.l.google.com:19302",
            "stun:stun1.l.google.com:19302",
        ]
        .into_iter()
        .map(|url| IceServer {
            urls: url.into(),
            username: None,
            credential: None,
        })
        .collect()
    })
}

fn access(result: RoomAccess) -> Result<(), &'static str> {
    match result {
        RoomAccess::Granted => Ok(()),
        RoomAccess::WrongPassword => Err("ui.voice.wrong_password"),
        RoomAccess::TooManyTries => Err("ui.voice.too_many_tries"),
        RoomAccess::Failed => Err("ui.voice.room_failed"),
    }
}

fn id(value: &Value, key: &str) -> Option<i32> {
    i32::try_from(value[key].as_i64()?).ok().filter(|n| *n > 0)
}

#[cfg(test)]
mod fixture;
