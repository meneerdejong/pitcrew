//! Port of `RaceDetectionService.cs` (`RaceUser` and `RaceDetectionResult` are the server connection's:
//! [`crate::api::RaceUser`], [`crate::api::RaceDetectionResult`]).
//!
//! The C# sends its report "fire and forget" on the thread pool and raises its events from there. Here the report
//! runs on a thread of its own ([`RaceDetectionService::run`] can be replaced, a test runs it in place), and its
//! answer is taken in, and the events raised, on the caller's thread: at the next
//! [`update_participants`](RaceDetectionService::update_participants) or [`pump`](RaceDetectionService::pump).

use std::sync::mpsc::{channel, Receiver, Sender};
use std::sync::Arc;

use pitcrew_core::championship::dotnet::is_white;
use pitcrew_core::models::TelemetryData;

use crate::api::{RaceDetectionResult, RaceUser};
use crate::race::clock::{self, Ticks, NEVER};
use crate::race::stand_ins::RacePresenceApi;

pub const HEARTBEAT_SECONDS: f64 = 15.0;

type Work = Box<dyn FnOnce() + Send>;

/// Detects PitCrew users in the same online session, whatever the game: by the names in the field (AMS2, LMU,
/// RaceRoom) and by the server's lobby id (LMU's server, Assetto Corsa's race.ini). Called from the telemetry loop;
/// talks to the server at most every 5 s on a change and every 15 s otherwise, so the server always has a fresh
/// report (it only matches reports of the last 30 s).
pub struct RaceDetectionService {
    api: Option<Arc<dyn RacePresenceApi + Send + Sync>>,
    last_track: String,
    last_participants: Vec<String>,
    last_check: Ticks,
    last_report: Ticks,
    is_in_race: bool,
    check_interval_seconds: f64,
    /// The clock, in seconds (a test sets its own).
    pub now: Box<dyn Fn() -> f64>,
    /// How a report to the server is run: on a new thread, unless replaced.
    pub run: Box<dyn Fn(Work)>,
    /// The online server of the session when the frames do not carry one: Assetto Corsa's race.ini, read once at
    /// the session start.
    pub online_lobby: Option<String>,
    last_lobby: Option<String>,
    detected_pit_crew_users: Vec<RaceUser>,
    active_race_channel_id: Option<i32>,
    answers: (Sender<Option<RaceDetectionResult>>, Receiver<Option<RaceDetectionResult>>),
    /// Fired when PitCrew users are detected in the same race.
    pub on_pit_crew_users_detected: Option<Box<dyn FnMut(&RaceDetectionResult)>>,
    /// Fired when a race channel becomes available.
    pub on_race_channel_available: Option<Box<dyn FnMut(i32)>>,
    /// Fired when the race ends (no more active participants).
    pub on_race_ended: Option<Box<dyn FnMut()>>,
}

impl Default for RaceDetectionService {
    fn default() -> Self {
        Self::new()
    }
}

impl RaceDetectionService {
    pub fn new() -> Self {
        RaceDetectionService {
            api: None,
            last_track: String::new(),
            last_participants: Vec::new(),
            last_check: NEVER,
            last_report: NEVER,
            is_in_race: false,
            check_interval_seconds: 5.0,
            now: Box::new(clock::wall_seconds),
            run: Box::new(|work| {
                std::thread::spawn(work);
            }),
            online_lobby: None,
            last_lobby: None,
            detected_pit_crew_users: Vec::new(),
            active_race_channel_id: None,
            answers: channel(),
            on_pit_crew_users_detected: None,
            on_race_channel_available: None,
            on_race_ended: None,
        }
    }

    pub fn initialize(&mut self, api: Arc<dyn RacePresenceApi + Send + Sync>) {
        self.api = Some(api);
    }

    pub fn detected_pit_crew_users(&self) -> &[RaceUser] {
        &self.detected_pit_crew_users
    }

    pub fn active_race_channel_id(&self) -> Option<i32> {
        self.active_race_channel_id
    }

    /// Takes in the server's answers that have come, and raises their events.
    pub fn pump(&mut self) {
        while let Ok(answer) = self.answers.1.try_recv() {
            let Some(result) = answer else { continue };
            self.detected_pit_crew_users = result.pit_crew_users.clone();
            if let Some(channel) = result.race_channel_id {
                if self.active_race_channel_id != Some(channel) {
                    self.active_race_channel_id = Some(channel);
                    if let Some(heard) = &mut self.on_race_channel_available {
                        heard(channel);
                    }
                }
            }
            if !result.pit_crew_users.is_empty() {
                if let Some(heard) = &mut self.on_pit_crew_users_detected {
                    heard(&result);
                }
            }
        }
    }

    /// Called from the telemetry timer (every 50 ms). Internally throttles to check every 5 seconds.
    pub fn update_participants(&mut self, data: Option<&TelemetryData>) {
        self.pump();
        let (Some(api), Some(data)) = (self.api.clone(), data) else {
            return;
        };

        // The names in the field (two or more: one is the player) and the server, when the game tells either.
        let mut names: Vec<String> = data
            .participants
            .iter()
            .filter(|p| p.is_active && !is_white(&p.name))
            .map(|p| p.name.clone())
            .collect();
        if names.len() < 2 {
            names.clear();
        }
        let lobby = match data.online_lobby_id.as_deref() {
            Some(id) if !id.is_empty() => Some(id.to_string()),
            _ => self.online_lobby.clone(),
        }
        .filter(|id| !id.is_empty());

        if names.is_empty() && lobby.is_none() {
            // Not in a multiplayer session
            if self.is_in_race {
                self.is_in_race = false;
                self.detected_pit_crew_users.clear();
                self.active_race_channel_id = None;
                self.clear_race_presence(&api);
                if let Some(heard) = &mut self.on_race_ended {
                    heard();
                }
            }
            return;
        }

        let now = clock::ticks((self.now)());
        if clock::seconds(now - self.last_check) < self.check_interval_seconds {
            return;
        }
        self.last_check = now;

        let track_name = data.track_name.clone();
        let changed = !self.is_in_race
            || track_name != self.last_track
            || lobby != self.last_lobby
            || names != self.last_participants;
        if !changed && clock::seconds(now - self.last_report) < HEARTBEAT_SECONDS {
            return;
        }

        self.last_track = track_name.clone();
        self.last_participants = names.clone();
        self.last_lobby = lobby.clone();
        self.last_report = now;
        self.is_in_race = true;

        // Fire and forget: don't block the telemetry timer
        let (player_name, session_type) =
            (data.player_name.clone(), format!("{:?}", data.session_state));
        let answers = self.answers.0.clone();
        (self.run)(Box::new(move || {
            let names: Vec<&str> = names.iter().map(String::as_str).collect();
            let result = api.update_race_presence(
                &player_name,
                &track_name,
                &session_type,
                &names,
                lobby.as_deref(),
            );
            let _ = answers.send(result);
        }));
        self.pump();
    }

    fn clear_race_presence(&self, api: &Arc<dyn RacePresenceApi + Send + Sync>) {
        let api = api.clone();
        (self.run)(Box::new(move || api.clear_race_presence()));
    }

    /// `Dispose`.
    pub fn dispose(&mut self) {
        if self.is_in_race {
            if let Some(api) = self.api.clone() {
                self.clear_race_presence(&api);
            }
        }
    }
}
