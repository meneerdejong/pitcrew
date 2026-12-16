//! Race matching is an explicit, per-driver preference. Only the telemetry worker
//! handles the field and the AC lobby hash. The GUI receives a confirmed channel id.
use super::*;
use pitcrew_core::models::TelemetryData;
use pitcrew_services::{
    api::RaceDetectionResult,
    race::{stand_ins::RacePresenceApi, RaceDetectionService},
};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Mutex,
};

pub(super) const PREF: &str = "ui_voice_race_detection";

#[derive(Default, Clone)]
pub(crate) struct Link(Arc<Mutex<Option<Arc<Binding>>>>);

struct Binding {
    api: Arc<PitCrewApiClient>,
    login: Arc<SetupCapabilityAuth>,
    active: AtomicBool,
    channel: Mutex<Option<i32>>,
    network: Mutex<()>,
}
impl Binding {
    fn current(&self) -> bool {
        self.api
            .capability_auth()
            .is_some_and(|a| Arc::ptr_eq(&self.login, &a))
    }
}
impl Link {
    fn bind(
        &self,
        api: &Arc<PitCrewApiClient>,
        bound: Option<&Weak<SetupCapabilityAuth>>,
    ) -> Option<i32> {
        let auth = api
            .capability_auth()
            .filter(|a| bound.is_some_and(|b| b.ptr_eq(&Arc::downgrade(a))));
        let mut current = self.0.lock().unwrap();
        if let Some(old) = current.as_ref() {
            if auth.as_ref().is_some_and(|a| Arc::ptr_eq(a, &old.login)) {
                return *old.channel.lock().unwrap();
            }
            old.active.store(false, Ordering::Release);
        }
        *current = auth.map(|login| {
            Arc::new(Binding {
                api: api.clone(),
                login,
                active: AtomicBool::new(true),
                channel: Mutex::new(None),
                network: Mutex::default(),
            })
        });
        None
    }
}

struct Report {
    driver: Arc<Binding>,
    live: AtomicBool,
}
impl RacePresenceApi for Report {
    fn update_race_presence(
        &self,
        player: &str,
        track: &str,
        session: &str,
        names: &[&str],
        lobby: Option<&str>,
    ) -> Option<RaceDetectionResult> {
        let _gate = self.driver.network.lock().unwrap();
        if !self.live.load(Ordering::Acquire)
            || !self.driver.active.load(Ordering::Acquire)
            || !self.driver.current()
        {
            return None;
        }
        self.driver.api.update_race_presence_for_profile(
            &self.driver.login,
            player,
            track,
            session,
            names,
            lobby,
        )
    }
    fn clear_race_presence(&self) {
        let _gate = self.driver.network.lock().unwrap();
        if self.driver.current() {
            self.driver
                .api
                .clear_race_presence_for_profile(&self.driver.login);
        }
    }
}

struct Active {
    session: i32,
    engaged: bool,
    report: Arc<Report>,
    detector: RaceDetectionService,
}
impl Drop for Active {
    fn drop(&mut self) {
        self.report.live.store(false, Ordering::Release);
        *self.report.driver.channel.lock().unwrap() = None;
        self.detector.dispose();
    }
}

#[derive(Default)]
pub(crate) struct Detection {
    active: Option<Active>,
    last_frame: Option<std::time::Instant>,
}
impl Detection {
    pub fn tick(
        &mut self,
        link: &Link,
        game: Option<&str>,
        id: i32,
        frame: Option<&TelemetryData>,
        live: bool,
    ) {
        let driver = link.0.lock().unwrap().clone();
        let Some(driver) = driver.filter(|d| d.current() && id > 0 && live) else {
            self.active = None;
            return;
        };
        if self
            .active
            .as_ref()
            .is_some_and(|a| a.session != id || !Arc::ptr_eq(&driver, &a.report.driver))
        {
            self.active = None;
        }
        let Some(frame) = frame else {
            if self
                .last_frame
                .is_some_and(|at| at.elapsed() > Duration::from_secs(2))
            {
                self.active = None;
            }
            return;
        };
        self.last_frame = Some(std::time::Instant::now());
        let active = self.active.get_or_insert_with(|| {
            let report = Arc::new(Report {
                driver: driver.clone(),
                live: AtomicBool::new(true),
            });
            let mut detector = RaceDetectionService::new();
            detector.initialize(report.clone());
            if game == Some("AC") {
                detector.online_lobby =
                    pitcrew_core::shared_memory::ac_online_lobby::read(None, None);
            }
            Active {
                session: id,
                engaged: false,
                report,
                detector,
            }
        });
        let field = frame
            .participants
            .iter()
            .filter(|p| p.is_active && !p.name.trim().is_empty())
            .take(2)
            .count()
            == 2;
        if !field
            && frame.online_lobby_id.as_deref().is_none_or(str::is_empty)
            && active.detector.online_lobby.is_none()
        {
            // Keep the idle detector so AC's race.ini is read once per session.
            // Drop pending replies as soon as the multiplayer field disappears.
            if active.engaged {
                self.active = None;
            }
            return;
        }
        active.engaged = true;
        active.detector.update_participants(Some(frame));
        *driver.channel.lock().unwrap() = active
            .detector
            .active_race_channel_id()
            .filter(|&ch| ch > 0);
    }
}

impl Voice {
    pub(crate) fn race(&mut self, link: &Link, api: &Arc<PitCrewApiClient>) -> Option<String> {
        self.race_on_server(link, api, allowed_server(api))
    }

    fn race_on_server(
        &mut self,
        link: &Link,
        api: &Arc<PitCrewApiClient>,
        reachable: bool,
    ) -> Option<String> {
        let bound = self
            .bound
            .as_ref()
            .filter(|_| self.auto_race && !self.blocked && reachable);
        let channel = link.bind(api, bound);
        if self.auto_room == channel {
            return None;
        }
        if let Some(old) = self.auto_room.take() {
            if self.approved.as_ref().is_some_and(|a| a.channel.id == old) {
                self.approved = None;
            }
            let pending = self.waiting.as_ref().is_some_and(|a| a.channel.id == old);
            if pending {
                self.waiting = None;
            }
            if pending && self.has_channel(true) {
                // A Join can be queued on the team socket before its confirmation.
                if let Some(session) = &self.session {
                    self.message = session.leave_channel(old).err();
                }
            } else if pending
                || self
                    .session
                    .as_ref()
                    .is_some_and(|s| s.status().rooms.contains_key(&old))
            {
                self.leave(old);
            }
        }
        let id = channel?;
        if self.opening.is_some()
            || self.next.is_some()
            || self.waiting.is_some()
            || self.approved.is_some()
        {
            return None;
        }
        self.auto_room = Some(id);
        if self
            .session
            .as_ref()
            .is_some_and(|s| s.status().rooms.contains_key(&id))
        {
            return None;
        }
        let name = self
            .channels
            .iter()
            .find(|room| room.id == id)
            .map(|room| room.name.clone())
            .unwrap_or_else(|| L::get_args("ui.voice.channel_name", &[id.into()]));
        // Matchmaking never opens a microphone. A live team conversation stays
        // on its original destination, even when the new race channel is ready.
        if self.mode == MicMode::OpenMic && !self.has_channel(true) {
            self.mode = MicMode::Mute;
            self.apply_mode();
        }
        self.approved = Some(Approved {
            channel: pitcrew_voice::Channel {
                id,
                name,
                team: false,
            },
            remember: None,
        });
        Some(L::get(if self.has_channel(true) {
            "ui.voice.race_room_with_team"
        } else {
            "ui.voice.players_detected"
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    use pitcrew_core::models::ParticipantData;

    fn signed() -> (TestServer, Arc<PitCrewApiClient>, Voice) {
        let server = TestServer::start();
        let api = Arc::new(PitCrewApiClient::new());
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"A","token":"first-fixture"}"#,
        );
        assert!(api.login("A", "fixture", None).success);
        server.take();
        let mut voice = Voice::default();
        voice.bound = api.capability_auth().as_ref().map(Arc::downgrade);
        (server, api, voice)
    }

    #[test]
    fn only_a_live_opted_in_field_joins_once_without_opening_a_mic() {
        let (server, api, mut voice) = signed();
        let link = Link::default();
        let mut detector = Detection::default();
        let mut frame = TelemetryData::default();
        frame.track_name = "Spa".into();
        frame.player_name = "A".into();
        frame.participants = ["A", "B", "inactive"]
            .into_iter()
            .map(|name| ParticipantData {
                name: name.into(),
                is_active: name != "inactive",
                ..Default::default()
            })
            .collect();

        assert!(voice.race_on_server(&link, &api, true).is_none());
        detector.tick(&link, Some("AMS2"), 3, Some(&frame), true);
        assert!(detector.active.is_none());
        voice.auto_race = true;
        voice.mode = MicMode::OpenMic;
        voice.race_on_server(&link, &api, true);
        detector.tick(&link, Some("AMS2"), 3, Some(&frame), false);
        assert!(detector.active.is_none());
        assert!(server.take().is_empty());

        server.push(200, r#"{"success":true,"race_channel_id":21}"#);
        for _ in 0..200 {
            detector.tick(&link, Some("AMS2"), 3, Some(&frame), true);
            if voice.race_on_server(&link, &api, true).is_some() {
                break;
            }
            std::thread::sleep(Duration::from_millis(5));
        }
        assert_eq!(voice.auto_room, Some(21));
        assert!(voice.mode == MicMode::Mute);
        assert!(voice
            .approved
            .as_ref()
            .is_some_and(|a| a.channel.id == 21 && !a.channel.team));
        assert!(voice.race_on_server(&link, &api, true).is_none());
        let calls = server.take();
        assert_eq!(calls.len(), 1);
        assert_eq!(calls[0].target, "/api/voice/race-presence");
        let body: serde_json::Value = serde_json::from_str(&calls[0].text()).unwrap();
        assert_eq!(body["participant_names"], serde_json::json!(["A", "B"]));
        voice.auto_race = false;
        voice.race_on_server(&link, &api, true);
        assert!(voice.approved.is_none());
        detector.tick(&link, Some("AMS2"), 3, Some(&frame), true);
        for _ in 0..200 {
            let got = server.take();
            if !got.is_empty() {
                assert_eq!(got[0].method, "DELETE");
                assert_eq!(got[0].target, "/api/voice/race-presence");
                return;
            }
            std::thread::sleep(Duration::from_millis(5));
        }
        panic!("no presence cleanup");
    }

    #[test]
    fn a_queued_field_cannot_be_submitted_or_cleared_on_another_login() {
        let (server, api, mut voice) = signed();
        voice.auto_race = true;
        let link = Link::default();
        voice.race_on_server(&link, &api, true);
        let old = link.0.lock().unwrap().clone().unwrap();
        let report = Report {
            driver: old,
            live: AtomicBool::new(true),
        };
        api.logout();
        server.push(
            200,
            r#"{"user_id":43,"username":"B","token":"second-fixture"}"#,
        );
        assert!(api.login("B", "fixture", None).success);
        server.take();
        assert!(report
            .update_race_presence("A", "x", "Race", &["A", "B"], None)
            .is_none());
        report.clear_race_presence();
        assert!(api
            .update_race_presence_for_profile(
                &report.driver.login,
                "A",
                "x",
                "Race",
                &["A", "B"],
                None
            )
            .is_none());
        api.clear_race_presence_for_profile(&report.driver.login);
        voice.race_on_server(&link, &api, true);
        assert!(link.0.lock().unwrap().is_none());
        assert!(server.take().is_empty());
    }
}
