//! Port of `SessionHost.cs`.
//!
//! The parts of the app that are not ported yet (the coaching engine, corner detection, the voice chat, the AI chat)
//! come in as the traits of [`stand_ins`](crate::race::stand_ins). The `Debug.WriteLine` lines of the C# (every three
//! seconds) are left out; the window's status still comes every three seconds.

use std::cell::RefCell;
use std::collections::HashMap;
use std::rc::Rc;

use pitcrew_core::models::TelemetryData;

use crate::race::clock::{self, Ticks, NEVER};
use crate::race::participant_tracker::{NoEvents, ParticipantTracker, TrackerEvents};
use crate::race::race_data_summarizer::RaceDataSummarizer;
use crate::race::session_recorder::SessionRecorder;
use crate::race::stand_ins::{AiChat, CornerDetection, HostCoaching, LiveCoaching, VoiceChat};

/// The window's part of a frame, in the order it ran (`SessionHost.IHooks`).
pub trait HostHooks {
    /// First, for every frame: the app's own bookkeeping (when the last frame came, the corner weather).
    fn frame_arrived(&mut self, t: &TelemetryData);
    /// After the spotter: the HUD, the pedal graph, the VR overlay.
    fn show(&mut self, t: &TelemetryData);
    /// The HUD mode as the coaches need it, read before the session work.
    fn drift_mode(&mut self) -> bool;
    fn destruction_mode(&mut self) -> bool;
    fn rally_mode(&mut self) -> bool;
    /// Before the session work: the drift data source (the AC app must see that we listen).
    fn before_session(&mut self, t: &TelemetryData);
    /// The voices on or off, at the start of the session work.
    fn voices_on(&mut self) -> bool;
    /// A replay or another car on screen: no session work this tick.
    fn other_car_frame(&mut self, t: &TelemetryData);
    /// The recording took the frame: the delta, the live dashboard.
    fn session_frame(&mut self, t: &TelemetryData);
    /// The field was updated (the AI laps).
    fn field_updated(&mut self, t: &TelemetryData);
    /// The coaches analysed the frame (the championship's finish).
    fn analysed(&mut self, t: &TelemetryData);
    /// After the session work: the drift, destruction and rally modes.
    fn after_session(&mut self, t: &TelemetryData);
    /// Every three seconds: the frame in the window title, for watching.
    fn show_status(&mut self, t: &TelemetryData);
}

/// The coaching engine, shared: the host drives it and the chat context reads it.
pub struct SharedCoaching<C: HostCoaching>(pub Rc<RefCell<C>>);

impl<C: HostCoaching> LiveCoaching for SharedCoaching<C> {
    fn carlo_strategy_context(&self) -> Option<String> {
        self.0.borrow().carlo_strategy_context()
    }

    fn tyre_wear_per_lap(&self) -> Option<Vec<f32>> {
        self.0.borrow().tyre_wear_per_lap()
    }

    fn fuel_per_lap(&self) -> f32 {
        self.0.borrow().fuel_per_lap()
    }
}

/// A telemetry frame through everything that doesn't need a screen, in the order the app's timer always did it: the
/// verdict on the frame, the spotter, the coaches' modes, the recording and the session (`SessionRecorder`), the
/// field, the coaches' analysis, corner detection, the voice-chat race, the AI coaches' context, the setup and the
/// frame itself.
pub struct SessionHost<C: HostCoaching + 'static> {
    hooks: Box<dyn HostHooks>,
    recorder: SessionRecorder,
    coaching: Rc<RefCell<C>>,
    tracker: Rc<ParticipantTracker>,
    /// Who hears the tracker's events (the commentary, when the coaching engine has attached one).
    pub tracker_events: Box<dyn TrackerEvents>,
    corner_detection: Box<dyn CornerDetection>,
    voice_chat: Box<dyn VoiceChat>,
    summarizer: RaceDataSummarizer,
    ai_chat: Box<dyn AiChat>,
    trained_context: Rc<RefCell<HashMap<String, String>>>,

    data_summarizer_counter: i32,
    live_context_counter: i32,
    last_debug_output: Ticks,
    /// The clock, in seconds (`DateTime.Now`).
    pub now: Box<dyn Fn() -> f64>,
}

impl<C: HostCoaching + 'static> SessionHost<C> {
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        hooks: Box<dyn HostHooks>,
        recorder: SessionRecorder,
        coaching: Rc<RefCell<C>>,
        tracker: Rc<ParticipantTracker>,
        corner_detection: Box<dyn CornerDetection>,
        voice_chat: Box<dyn VoiceChat>,
        summarizer: RaceDataSummarizer,
        ai_chat: Box<dyn AiChat>,
        trained_context: Rc<RefCell<HashMap<String, String>>>,
    ) -> Self {
        SessionHost {
            hooks,
            recorder,
            coaching,
            tracker,
            tracker_events: Box::new(NoEvents),
            corner_detection,
            voice_chat,
            summarizer,
            ai_chat,
            trained_context,
            data_summarizer_counter: 0,
            live_context_counter: 0,
            last_debug_output: NEVER,
            now: Box::new(clock::wall_seconds),
        }
    }

    pub fn recorder(&mut self) -> &mut SessionRecorder {
        &mut self.recorder
    }

    pub fn summarizer(&self) -> &RaceDataSummarizer {
        &self.summarizer
    }

    /// One frame from the game.
    pub fn tick(&mut self, t: &TelemetryData) {
        let voices = self.hooks.voices_on();
        self.coaching.borrow_mut().set_tts_enabled(voices);
        let game = self.recorder.game_name();
        let watching = self.coaching.borrow_mut().update_replay_viewing(t, &game);
        self.hooks.frame_arrived(t);

        // Live driving, a new frame, the player's own car: decided once for everything below.
        self.recorder.classify(t, watching);

        // The spotter before anything else (the HUD, the VR overlay, the session work): "car left" may not be late.
        // The modes it checks are the previous tick's.
        if !watching {
            self.coaching.borrow_mut().update_spotter(t);
        }

        self.hooks.show(t);

        // AMS2 and RaceRoom: their setup screen, in the garage too (where no frame counts as driving), whatever the
        // frame is taken for: only a picture that reads as the setup screen is used.
        if !watching {
            let game = self.recorder.game_name();
            self.coaching.borrow_mut().watch_setup_screen(t, &game);
        }

        if watching {
            self.recorder.hold_for_replay();
            self.hooks.show_status(t);
            return;
        }

        // Before the session: decides Jack's opening. Drift and destruction: no race commentary.
        let drift = self.hooks.drift_mode();
        self.coaching.borrow_mut().set_drift_mode(drift);
        let destruction = self.hooks.destruction_mode();
        self.coaching.borrow_mut().set_destruction_mode(destruction);
        let rally = self.hooks.rally_mode();
        self.coaching.borrow_mut().set_rally_mode(rally);
        self.hooks.before_session(t); // apart from drift mode: the AC app must see that we listen
        self.handle_session(t);
        self.hooks.after_session(t);

        // Feed telemetry to corner detection (20 Hz): the corner passes it saves are driving data too.
        if self.recorder.live_filter().recordable() {
            self.corner_detection.process_telemetry(t);
        }

        // Feed telemetry to voice chat for race detection
        self.voice_chat.update_telemetry(t);

        // Update the AI chat context snapshot every 5 seconds (every 100th tick at 20 Hz)
        self.data_summarizer_counter += 1;
        if self.data_summarizer_counter >= 100 {
            self.data_summarizer_counter = 0;
            self.summarizer.set_live_session(
                t,
                self.corner_detection.current_corners(),
                self.corner_detection.analysis(),
                Some(Rc::new(SharedCoaching(self.coaching.clone()))),
            );
        }

        // Update the trained context for the AI coaches every 30 seconds (600 ticks at 20 Hz)
        self.live_context_counter += 1;
        if self.ai_chat.is_configured() && self.live_context_counter >= 600 {
            self.live_context_counter = 0;
            let mut context = self.trained_context.borrow_mut();
            for persona in ["Jack", "Carlo", "Fred"] {
                context.insert(persona.to_string(), self.summarizer.get_persona_context(persona));
            }
        }

        // Every 3 seconds when connected: also in the title, for watching
        let now = clock::ticks((self.now)());
        if clock::seconds(now - self.last_debug_output) >= 3.0 {
            self.last_debug_output = now;
            self.hooks.show_status(t);
        }

        // Capture the full car setup on the first frame with speed > 5 m/s (avoids loading screen zeros)
        self.recorder.capture_setup_if_due(t);

        // Only the player's live driving is recorded (LiveFrameFilter).
        self.recorder.save_telemetry_if_live(t);
    }

    fn handle_session(&mut self, t: &TelemetryData) {
        // Update the coaching engine's TTS setting
        let voices = self.hooks.voices_on();
        self.coaching.borrow_mut().set_tts_enabled(voices);

        // The recording: live frames, session start and change, laps (SessionRecorder). False for a replay or
        // another car on screen: nothing more this tick.
        if !self.recorder.frame(t) {
            self.hooks.other_car_frame(t);
            return;
        }
        self.hooks.session_frame(t);

        // Update the participant tracker (1 Hz internally)
        self.tracker.update(t, self.tracker_events.as_mut());
        self.hooks.field_updated(t);

        // Run the coaching analysis (checks fuel, tyres, position, etc.)
        self.coaching.borrow_mut().analyze_telemetry(t);
        self.hooks.analysed(t);

        // Session end - when we exit to menu
        self.recorder.end_if_in_menu(t);
    }
}
