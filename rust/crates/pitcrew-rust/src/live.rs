//! Own the game readers on the telemetry worker. The desktop host polls at 20 Hz and
//! checks running games every two seconds, as in LinuxDesktopHost.Telemetry.cs.

pub(crate) mod selection;
use selection::Selection;
use crate::modes::{ModeInput, ModeReader};
use pitcrew_core::shared_memory::{
    AcCompetizioneSharedMemoryReader, AcEvoSharedMemoryReader, AcSharedMemoryReader,
    AcrSharedMemoryReader, Ams2SharedMemoryReader, BeamNgUdpReader, DirtRally2UdpReader,
    LmuSharedMemoryReader, RaceRoomSharedMemoryReader, RbrUdpReader, TelemetryReader,
};
use pitcrew_core::{
    drift::ProximitySource, models::TelemetryData, shared_memory::AcProximityServer,
};
use std::time::{Duration, Instant};

pub const POLL_INTERVAL: Duration = Duration::from_millis(50);
const DETECT_INTERVAL: Duration = Duration::from_secs(2);
const FRAME_EXPIRY: Duration = Duration::from_secs(2);

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LiveStatus {
    pub game: Option<&'static str>,
    pub connected: bool,
    pub frame: Option<FrameStatus>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct FrameStatus {
    pub track: String,
    pub car: String,
    pub lap: i32,
    pub sector: i32,
    pub speed_kph: f32,
    pub lap_time: f32,
}

impl From<&TelemetryData> for FrameStatus {
    fn from(frame: &TelemetryData) -> Self {
        Self {
            track: frame.track_name.clone(),
            car: frame.car_name.clone(),
            lap: frame.current_lap,
            sector: frame.current_sector,
            speed_kph: frame.speed_kph(),
            lap_time: frame.current_lap_time,
        }
    }
}

struct Source {
    reader: Box<dyn ModeReader>,
    running: Box<dyn Fn() -> bool + Send>,
}

impl Source {
    fn new(
        reader: impl TelemetryReader + 'static,
        running: impl Fn() -> bool + Send + 'static,
    ) -> Self {
        Self {
            reader: Box::new(reader),
            running: Box::new(running),
        }
    }
}

pub struct LiveTelemetry {
    sources: Vec<Source>,
    ac: AcProximityServer,
    limits:crate::measurements::Measurements,
    pub measurement: Option<std::sync::Arc<crate::measurements::Sample>>,
    active: Option<usize>,
    selection:Selection,
    last_detection: Option<Instant>,
    observed_process: bool,
    missed_checks: u8,
    last_frame: Option<Instant>,
    status: LiveStatus,
    stopped: bool,
    next_dirt_port: Option<u16>,
}

impl LiveTelemetry {
    pub fn new() -> Self {
        Self::with_sources(vec![
            Source::new(
                Ams2SharedMemoryReader::new(),
                Ams2SharedMemoryReader::is_game_process_running,
            ),
            Source::new(
                AcSharedMemoryReader::new(),
                AcSharedMemoryReader::is_game_process_running,
            ),
            Source::new(
                AcCompetizioneSharedMemoryReader::new(),
                AcCompetizioneSharedMemoryReader::is_game_process_running,
            ),
            Source::new(
                LmuSharedMemoryReader::new(),
                LmuSharedMemoryReader::is_game_process_running,
            ),
            Source::new(
                RaceRoomSharedMemoryReader::new(),
                RaceRoomSharedMemoryReader::is_game_process_running,
            ),
            Source::new(
                BeamNgUdpReader::new(),
                BeamNgUdpReader::is_game_process_running,
            ),
            Source::new(
                DirtRally2UdpReader::with_port(
                    crate::resources::data_root()
                        .ok()
                        .map_or(20777, |root| crate::integrations::dirt_port(&root)),
                ),
                DirtRally2UdpReader::is_game_process_running,
            ),
            Source::new(RbrUdpReader::new(), RbrUdpReader::is_game_process_running),
            Source::new(
                AcrSharedMemoryReader::new(),
                AcrSharedMemoryReader::is_game_process_running,
            ),
            Source::new(
                AcEvoSharedMemoryReader::new(),
                AcEvoSharedMemoryReader::is_game_process_running,
            ),
        ])
    }

    fn with_sources(sources: Vec<Source>) -> Self {
        Self {
            sources,
            ac: AcProximityServer::new(),
            limits:Default::default(),measurement:None,
            active: None,
            selection:Selection::default(),
            last_detection: None,
            observed_process: false,
            missed_checks: 0,
            last_frame: None,
            status: LiveStatus::default(),
            stopped: false,
            next_dirt_port: None,
        }
    }

    pub fn select(&mut self,selection:Selection) {
        if selection != self.selection {
            self.last_detection = None;
            self.observed_process = false;
            self.missed_checks = 0;
            self.selection = selection;
        }
    }

    pub fn game(&self) -> Option<&'static str> {
        self.status.game
    }

    pub fn mode_input(&self) -> ModeInput {
        let Some(index) = self.active else {
            return ModeInput::default();
        };
        let mut data = self.sources[index].reader.mode_input();
        if self.ac.is_listening() {
            data.proximity = self.ac.proximity();
        }
        data
    }

    /// Automatic detection has already checked the process. A manual network
    /// source can be on another PC, in which case local installation hints do not apply.
    pub fn waiting_game(&self) -> Option<&'static str> {
        (self.missed_checks == 0 && !self.status.connected &&
            (self.selection.reader().is_none() || self.observed_process))
            .then_some(self.status.game).flatten()
    }

    pub fn udp_error(&self) -> Option<(u16, bool)> {
        self.sources[self.active?].reader.udp_error()
    }

    pub fn status(&self) -> &LiveStatus {
        &self.status
    }

    /// Apply a new game UDP port when the current stage has ended.
    pub fn set_dirt_port(&mut self, port: u16) {
        self.next_dirt_port = Some(port);
    }

    pub fn poll(&mut self) -> Option<TelemetryData> {
        if let Some(port) = self.next_dirt_port {
            if let Some(i) = self
                .sources
                .iter()
                .position(|s| s.reader.game_name() == "DiRT Rally 2.0")
            {
                if self.active != Some(i) {
                    self.sources[i] = Source::new(
                        DirtRally2UdpReader::with_port(port),
                        DirtRally2UdpReader::is_game_process_running,
                    );
                    self.next_dirt_port = None;
                }
            }
        }
        self.poll_at(Instant::now())
    }

    fn poll_at(&mut self, now: Instant) -> Option<TelemetryData> {
        if self.stopped {
            return None;
        }
        if self
            .last_detection
            .is_none_or(|t| now.duration_since(t) >= DETECT_INTERVAL)
        {
            self.last_detection = Some(now);
            let selected = match self.selection.reader() {
                Some(name) => {
                    let chosen = self.sources.iter().position(|s| s.reader.game_name() == name);
                    // A manually selected UDP stream can come from another machine.
                    // Only require a local process after we have actually seen one.
                    let running = chosen.is_some_and(|i| (self.sources[i].running)());
                    self.observed_process |= running;
                    chosen.filter(|_| running || !self.observed_process)
                }
                None => self.active
                    .filter(|&i| (self.sources[i].running)())
                    .or_else(|| self.sources.iter().position(|s| (s.running)())),
            };
            // Closing a game from its results screen need not produce a menu
            // frame. Keep the session across one missed process check. A second
            // miss disconnects the reader and the worker finishes the drive.
            if selected.is_none() && self.active.is_some() {
                self.missed_checks += 1;
            } else {
                self.missed_checks = 0;
            }
            if selected != self.active && self.missed_checks != 1 {
                self.switch_to(selected);
            }
        }
        // Never feed stale shared memory to the recorder during the grace period.
        if self.missed_checks == 1 {
            self.expire_frame(now);
            return None;
        }

        let reader = &mut self.sources[self.active?].reader;
        let mut frame = if reader.is_connected() || reader.try_connect() {
            reader.read_telemetry()
        } else {
            None
        };
        self.status.connected = reader.is_connected();
        if let Some(data) = frame.as_mut() {
            if self.ac.is_listening() {
                if !self.ac.try_enrich_replay(data) {
                    self.ac.try_enrich_live(data);
                }
            }
            let csp=if self.ac.is_listening() && !data.viewing_other_car {
                self.ac.try_get_track_limits(&data.track_name,&data.track_variation,&data.car_name)
            } else {None};
            self.measurement=self.limits.enrich(data,self.status.game.unwrap_or(""),csp);
            self.last_frame = Some(now);
            self.status.frame = Some(FrameStatus::from(&*data));
        } else {
            self.expire_frame(now);
        }
        frame
    }

    fn expire_frame(&mut self, now: Instant) {
        if !self.status.connected || self.last_frame.is_some_and(|t| now.duration_since(t) >= FRAME_EXPIRY) {
            self.last_frame = None;
            self.status.frame = None;
            self.measurement=None;
        }
    }

    fn switch_to(&mut self, selected: Option<usize>) {
        if let Some(old) = self.active.take() {
            self.sources[old].reader.disconnect();
        }
        let assetto =
            selected.is_some_and(|i| self.sources[i].reader.game_name() == "Assetto Corsa");
        if assetto {
            self.ac.start();
        } else if self.ac.is_listening() {
            self.ac.stop();
        }
        self.limits.reset();self.measurement=None;
        self.active = selected;
        self.last_frame = None;
        self.status = LiveStatus {
            game: selected.map(|i| self.sources[i].reader.game_name()),
            ..Default::default()
        };
    }

    pub fn stop(&mut self) {
        self.stopped = true;
        self.switch_to(None);
    }
}

impl Drop for LiveTelemetry {
    fn drop(&mut self) {
        self.stop();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_core::shared_memory::ConnectionChanged;
    use std::sync::{Arc, Mutex};

    #[derive(Default)]
    struct State {
        running: bool,
        accepts_connection: bool,
        disconnects: usize,
        frame: Option<TelemetryData>,
    }

    struct Fake {
        name: &'static str,
        state: Arc<Mutex<State>>,
        connected: bool,
    }

    impl TelemetryReader for Fake {
        fn game_name(&self) -> &'static str {
            self.name
        }
        fn is_connected(&self) -> bool {
            self.connected
        }
        fn set_connection_changed(&mut self, _: Option<ConnectionChanged>) {}
        fn try_connect(&mut self) -> bool {
            self.connected = self.state.lock().unwrap().accepts_connection;
            self.connected
        }
        fn disconnect(&mut self) {
            self.connected = false;
            self.state.lock().unwrap().disconnects += 1;
        }
        fn read_telemetry(&mut self) -> Option<TelemetryData> {
            self.state.lock().unwrap().frame.take()
        }
    }

    fn fake(name: &'static str) -> (Source, Arc<Mutex<State>>) {
        let state = Arc::new(Mutex::new(State::default()));
        let reader = Fake {
            name,
            state: state.clone(),
            connected: false,
        };
        let observed = state.clone();
        (
            Source::new(reader, move || observed.lock().unwrap().running),
            state,
        )
    }

    #[test]
    fn manual_network_source_connects_even_without_a_local_game_process(){
        let (ams,ams_state)=fake("Automobilista 2");let (net,net_state)=fake("DiRT Rally 2.0");
        ams_state.lock().unwrap().running=true;net_state.lock().unwrap().accepts_connection=true;
        let dir=tempfile::tempdir().unwrap();
        let db=pitcrew_services::storage::LocalTelemetryStore::new();
        assert!(db.initialize(Some(dir.path().to_str().unwrap())));
        db.save_coach_setting("ui_game","DR2").unwrap();
        let mut live=LiveTelemetry::with_sources(vec![ams,net]);
        let now=Instant::now();live.poll_at(now);assert_eq!(live.game(),Some("Automobilista 2"));
        live.select(Selection::load(&db));net_state.lock().unwrap().frame=Some(TelemetryData::default());
        assert!(live.poll_at(now+Duration::from_millis(50)).is_some());
        assert_eq!(live.game(),Some("DiRT Rally 2.0"));
        live.select(Selection::default());live.poll_at(now+Duration::from_millis(100));
        assert_eq!(live.game(),Some("Automobilista 2"));assert_eq!(net_state.lock().unwrap().disconnects,1);
    }
    #[test]
    fn detect_reconnect_and_expire_a_missing_frame() {
        let (source, state) = fake("Game");
        let mut live = LiveTelemetry::with_sources(vec![source]);
        let start = Instant::now();
        assert!(live.poll_at(start).is_none());
        assert_eq!(live.game(), None);

        state.lock().unwrap().running = true;
        let detect = start + DETECT_INTERVAL;
        assert!(live.poll_at(detect).is_none());
        assert_eq!(live.game(), Some("Game"));
        assert!(!live.status().connected);

        let read = detect + POLL_INTERVAL;
        {
            let mut state = state.lock().unwrap();
            state.accepts_connection = true;
            state.frame = Some(TelemetryData {
                track_name: "Spa".into(),
                car_name: "GT3".into(),
                current_lap: 4,
                current_sector: 3,
                speed: 50.0,
                current_lap_time: 41.5,
                ..Default::default()
            });
        }
        assert!(live.poll_at(read).is_some());
        assert_eq!(
            live.status().frame.as_ref().unwrap(),
            &FrameStatus {
                track: "Spa".into(),
                car: "GT3".into(),
                lap: 4,
                sector: 3,
                speed_kph: 180.0,
                lap_time: 41.5
            }
        );
        assert!(live.poll_at(read + POLL_INTERVAL).is_none());
        assert!(live.status().frame.is_some());
        assert!(live.poll_at(read + FRAME_EXPIRY).is_none());
        assert!(live.status().connected);
        assert!(live.status().frame.is_none());
    }

    #[test]
    fn closing_from_results_needs_two_misses_then_reconnects_on_restart() {
        let dir = tempfile::tempdir().unwrap();
        let db = pitcrew_services::storage::LocalTelemetryStore::new();
        assert!(db.initialize(dir.path().to_str()));
        db.save_coach_setting("ui_game", "RR").unwrap();
        for choice in [Selection::default(), Selection::load(&db)] {
            let (source, state) = fake("RaceRoom Racing Experience");
            let mut live = LiveTelemetry::with_sources(vec![source]);
            live.select(choice);
            let start = Instant::now();
            let check = |n: u32| start + DETECT_INTERVAL * n;
            state.lock().unwrap().accepts_connection = true;
            state.lock().unwrap().running = true;
            live.poll_at(start);
            state.lock().unwrap().running = false;
            state.lock().unwrap().frame = Some(TelemetryData::default());
            assert!(live.poll_at(check(1)).is_none());
            assert!(live.poll_at(check(1) + POLL_INTERVAL).is_none());
            assert_eq!(live.game(), Some("RaceRoom Racing Experience"));
            state.lock().unwrap().running = true;
            assert!(live.poll_at(check(2)).is_some());
            state.lock().unwrap().running = false;
            live.poll_at(check(3));
            assert_eq!(state.lock().unwrap().disconnects, 0);
            live.poll_at(check(4));
            assert_eq!(live.status(), &LiveStatus::default());
            live.poll_at(check(5));
            assert_eq!(live.game(), None);
            assert_eq!(state.lock().unwrap().disconnects, 1);
            state.lock().unwrap().running = true;
            live.poll_at(check(6));
            assert_eq!(live.game(), Some("RaceRoom Racing Experience"));
        }
    }

    #[test]
    fn retains_the_active_game_then_switches_and_stops_once() {
        let (a, first) = fake("First");
        let (b, second) = fake("Second");
        let mut live = LiveTelemetry::with_sources(vec![a, b]);
        let start = Instant::now();
        second.lock().unwrap().running = true;
        live.poll_at(start);
        first.lock().unwrap().running = true;
        live.poll_at(start + DETECT_INTERVAL);
        assert_eq!(live.game(), Some("Second"));

        second.lock().unwrap().running = false;
        live.poll_at(start + DETECT_INTERVAL * 2);
        assert_eq!(live.game(), Some("First"));
        assert_eq!(second.lock().unwrap().disconnects, 1);
        live.stop();
        assert!(live.poll_at(start + DETECT_INTERVAL * 3).is_none());
        assert_eq!(live.status(), &LiveStatus::default());
        drop(live);
        assert_eq!(first.lock().unwrap().disconnects, 1);
    }
}
