//! Resolve access before touching the current rooms. Only a confirmed join can
//! become a microphone target or replace a stored team room password.
use super::*;

pub(super) struct Approved {
    pub channel: pitcrew_voice::Channel,
    pub remember: Option<(String, String)>,
}

pub(super) struct Opening {
    result: mpsc::Receiver<Result<Approved, &'static str>>,
    retry: Option<(Ask, String)>,
}

fn retry(room: &Room) -> Option<(Ask, String)> {
    match room {
        Room::Team { name, .. } => Some((Ask::Team, name.clone())),
        Room::Create { name, .. } => Some((Ask::New, name.clone())),
        Room::Channel {
            id,
            name,
            password: Some(_),
        } => Some((Ask::Locked(*id, name.clone()), name.clone())),
        _ => None,
    }
}

impl Voice {
    pub(super) fn join(&mut self, room: Room, team: bool) {
        if self.blocked
            || self.opening.is_some()
            || self.next.is_some()
            || self.waiting.is_some()
            || self.approved.is_some()
        {
            return;
        }
        self.message = None;
        self.next = Some((room, team));
    }

    fn resolve(&mut self, api: &Arc<PitCrewApiClient>) {
        let Some((room, team)) = self.next.take() else {
            return;
        };
        let Some(auth) = api.capability_auth() else {
            return;
        };
        let (tx, result) = mpsc::sync_channel(1);
        let api = api.clone();
        self.opening = Some(Opening {
            result,
            retry: retry(&room),
        });
        std::thread::spawn(move || {
            let current = || {
                api.capability_auth()
                    .is_some_and(|active| Arc::ptr_eq(&auth, &active))
            };
            if !current() {
                return;
            }
            let remember = match &room {
                Room::Team { name, password }
                | Room::Channel {
                    name,
                    password: Some(password),
                    ..
                } => Some((name.clone(), password.clone())),
                _ => None,
            };
            let approved = room
                .resolve(&api, team)
                .map(|channel| Approved { channel, remember });
            if current() {
                let _ = tx.send(approved);
            }
        });
    }

    fn admission(&mut self) {
        let Some(opening) = &self.opening else {
            return;
        };
        let reply = match opening.result.try_recv() {
            Ok(reply) => reply,
            Err(mpsc::TryRecvError::Empty) => return,
            Err(_) => Err("ui.voice.room_failed"),
        };
        let retry = self.opening.take().and_then(|o| o.retry);
        match reply {
            Ok(approved) => self.approved = Some(approved),
            Err(key) => {
                self.message = Some(key);
                if let Some((ask, name)) = retry {
                    self.dialog = Some(Dialog {
                        ask,
                        name,
                        password: String::new(),
                        problem: Some(L::get(key)),
                    });
                }
            }
        }
    }

    pub(super) fn connect(&mut self, api: &Arc<PitCrewApiClient>, store: &LocalTelemetryStore) {
        if self.session.as_ref().is_some_and(|s| s.status().finished) {
            self.message = self.session.take().map(|s| s.status().message);
            self.ptt = false;
            self.held = None;
            self.target = None;
            self.waiting = None;
            self.loaded = false;
        }
        if !self.auto_race
            && self
                .approved
                .as_ref()
                .is_some_and(|a| self.auto_room == Some(a.channel.id))
        {
            self.approved = None;
        }
        self.resolve(api);
        self.admission();
        if self.approved.is_some() {
            // The one-room quick switch may finish HTTP before the old socket
            // has left the team room. Never queue a join on a closing session.
            if self.session.as_ref().is_some_and(Session::leaving) {
                return;
            }
            if let Some(listener) = &self.listener {
                listener.stop();
                if !listener.finished() {
                    return;
                }
            }
            if self.listener.take().is_some() {
                self.events.disconnected();
            }
            let approved = self.approved.take().unwrap();
            let ch = &approved.channel;
            let result = if let Some(session) = &self.session {
                session.join(ch.clone())
            } else {
                let room = Room::Channel {
                    id: ch.id,
                    name: ch.name.clone(),
                    password: None,
                };
                let muted = self.muted.iter().copied().collect::<Vec<_>>();
                Session::start_configured(
                    api.clone(),
                    room,
                    Some(self.events.clone()),
                    ch.team,
                    &muted,
                )
                .map(|session| self.session = Some(session))
            };
            match result {
                Ok(()) => self.waiting = Some(approved),
                Err(key) => self.message = Some(key),
            }
        }
        if self.session.is_none() && self.listener.is_none() && self.bound.is_some() {
            self.listener = Watcher::start(api.clone(), self.events.clone());
        }
        let Some(status) = self.session.as_ref().map(Session::status) else {
            return;
        };
        if let Some(waiting) = self.waiting.as_ref() {
            if status
                .rooms
                .get(&waiting.channel.id)
                .is_some_and(|room| room.team == waiting.channel.team)
            {
                let approved = self.waiting.take().unwrap();
                self.loaded = false;
                self.message = None;
                // Joining a second room never silently moves an already live mic.
                if self.target.is_none()
                    && !(self.mode == MicMode::OpenMic
                        && self.auto_room == Some(approved.channel.id))
                    && (self.mode != MicMode::OpenMic
                        || self
                            .route_team
                            .is_none_or(|team| team == approved.channel.team))
                {
                    self.target = Some(approved.channel.id);
                }
                if let Some((name, password)) = approved.remember {
                    self.remember(store, name, password);
                }
            } else if matches!(
                status.message,
                "ui.voice.room_locked" | "ui.voice.room_full" | "ui.voice.room_failed"
            ) {
                self.waiting = None;
                self.message = Some(status.message);
            }
        }
        // A missing target never falls back to another audience.
        if self
            .target
            .is_some_and(|id| !status.rooms.contains_key(&id))
            && status.joined
        {
            self.target = None;
            self.ptt = false;
        }
        if self.mode == MicMode::OpenMic
            && self.message.is_none()
            && self.target.is_some_and(|id| status.rooms.contains_key(&id))
            && !self.microphone_busy()
        {
            self.apply_mode();
        }
    }

    pub(super) fn leave(&mut self, id: i32) {
        let Some(session) = &self.session else { return };
        if session.status().rooms.len() <= 1 {
            session.leave();
        } else {
            self.message = session.leave_channel(id).err();
        }
        if self.target == Some(id) {
            // The quick switch can open a public room automatically. A live
            // team microphone must not continue broadcasting to the new room.
            if self.mode == MicMode::OpenMic {
                self.mode = MicMode::Mute;
            }
            self.target = None;
            self.ptt = false;
        }
        if self.held == Some(id) {
            self.held = None;
        }
        self.loaded = false;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn denied_team_access_reopens_the_dialog_without_the_password() {
        let mut v = Voice::default();
        v.last_name = "Previous".into();
        let (tx, result) = mpsc::sync_channel(1);
        v.opening = Some(Opening {
            result,
            retry: Some((Ask::Team, "Attempt".into())),
        });
        assert!(tx.send(Err("ui.voice.wrong_password")).is_ok());
        v.admission();
        let dialog = v.dialog.as_ref().unwrap();
        assert_eq!(dialog.name, "Attempt");
        assert!(dialog.password.is_empty());
        assert_eq!(dialog.problem, Some(L::get("ui.voice.wrong_password")));
        assert_eq!(v.last_name, "Previous");
        assert!(v.approved.is_none() && v.waiting.is_none());
    }
    #[test]
    fn pending_logout_discards_room_requests_undelivered_audio_and_the_previous_driver() {
        let mut voice = Voice::default();
        voice.last_team = Some(("red".into(), "fixture-only".into()));
        voice.held = Some(8);
        voice.target = Some(8);
        voice.ptt = true;
        voice.join(Room::Public, false);
        voice.sync_account(
            &Arc::new(PitCrewApiClient::new()),
            &LocalTelemetryStore::new(),
            true,
        );
        assert!(voice.switching());
        assert!(voice.last_team.is_none() && voice.target.is_none() && voice.held.is_none());
        assert!(voice.next.is_none() && !voice.ptt);
        voice.join(Room::Public, false);
        assert!(voice.next.is_none());
    }
}
