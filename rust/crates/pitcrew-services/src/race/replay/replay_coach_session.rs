//! Port of `Replay/ReplayCoachSession.cs`.

use std::cell::{Cell, RefCell};
use std::collections::VecDeque;
use std::rc::Rc;

use pitcrew_core::models::{GameState, RaceState, SessionState, TelemetryData};

use crate::commentary::{
    AiAnswer, AiCancel, AiColour, AiPoll, Air, PhraseBook, RaceCommentary, RaceFacts, WatchIntro,
};
use crate::race::clock::{self, Clock, Ticks};
use crate::race::participant_tracker::ParticipantTracker;

use super::replay_driving_review::ReplayDrivingReview;
use super::replay_frame_clock::{Change, ReplayFrameClock};
use super::replay_games::ReplayGames;
use super::replay_mode::ReplayMode;
use super::replay_solo_commentary::ReplaySoloCommentary;

/// The AI behind Fred's quiet-spell line, as the driver set it (`None`: off); shared with the commentary's request.
type AiSlot = Rc<RefCell<Option<Box<dyn AiColour>>>>;

/// `ReplayCoachSession.RequestColour`: the AI, at most eight requests an hour of real time.
struct RequestColour {
    ask: AiSlot,
    requests: Rc<RefCell<VecDeque<Ticks>>>,
    wall_clock: Clock,
}

impl AiColour for RequestColour {
    fn ask(
        &mut self,
        persona: &str,
        facts: &RaceFacts,
        cancel: &AiCancel,
    ) -> Result<Box<dyn AiAnswer>, String> {
        let mut slot = self.ask.borrow_mut();
        let Some(ask) = slot.as_mut().filter(|_| !cancel.is_cancelled()) else {
            return Ok(Box::new(AiPoll::Done(None)));
        };
        let now = clock::ticks((self.wall_clock)());
        {
            let mut requests = self.requests.borrow_mut();
            while requests
                .front()
                .is_some_and(|first| clock::seconds(now - first) >= 3600.0)
            {
                requests.pop_front();
            }
            if requests.len() >= 8 {
                return Ok(Box::new(AiPoll::Done(None)));
            }
            requests.push_back(now);
        }
        ask.ask(persona, facts, cancel)
    }
}

/// Coaches native game replays without touching live recording, learned references, fuel models or cues. Adapter
/// evidence separates a named scoring field from coherent focus-car measurements. A manual read-only mode handles
/// feeds without a replay flag, but cannot supply replay packets that a game does not emit.
pub struct ReplayCoachSession {
    responses: Rc<dyn PhraseBook>,
    air: Rc<dyn Air>,
    stop_speech: Box<dyn FnMut()>,
    clock: ReplayFrameClock,
    /// `_clock.ElapsedSeconds`, where the tracker's and the commentary's clocks read it.
    elapsed: Rc<Cell<f64>>,
    review: ReplayDrivingReview,
    solo: ReplaySoloCommentary,
    // Real-time budget survives scrubbing, pausing and reopening a replay. Starting a new observation window must
    // not reset paid model requests. The callback is optional; all rule-based commentary remains available without
    // it.
    ai_requests: Rc<RefCell<VecDeque<Ticks>>>,
    paused: bool,
    reset_on_resume: bool,
    game: String,
    field_available: bool,
    focus_id: String,
    last_frame_at: Ticks,
    /// Fred opens a watched race once (`WatchIntro`), not again after a scrub or a pause: the race (game, track,
    /// session) he opened last, and the one on screen.
    introduced_for: String,
    intro_key: String,
    spectating_now: bool,
    pub manual_viewing: bool,
    /// Commentary mode: a live frame of another car than the player's (spectating an online race) is watched as a
    /// replay is, so Fred commentates the race while the player is not driving in it.
    pub spectating: bool,
    watching: bool,
    playing: bool,
    tracker: Rc<ParticipantTracker>,
    commentary: Option<RaceCommentary>,
    /// The wall clock, in seconds (`WallClock`, `DateTime.UtcNow` by default).
    pub wall_clock: Clock,
    pub corner_name: Option<Rc<dyn Fn(f32) -> String>>,
    ai_colour: AiSlot,
    session: SessionState,
    /// Fred as a running story (commentary mode), for the commentary made at the next baseline.
    pub continuous: bool,
}

impl ReplayCoachSession {
    pub fn new(
        responses: Rc<dyn PhraseBook>,
        air: Rc<dyn Air>,
        stop_speech: Box<dyn FnMut()>,
    ) -> Self {
        ReplayCoachSession {
            solo: ReplaySoloCommentary::new(responses.clone(), air.clone()),
            responses,
            air,
            stop_speech,
            clock: ReplayFrameClock::new(),
            elapsed: Rc::new(Cell::new(0.0)),
            review: ReplayDrivingReview::new(),
            ai_requests: Rc::new(RefCell::new(VecDeque::new())),
            paused: false,
            reset_on_resume: false,
            game: String::new(),
            field_available: false,
            focus_id: String::new(),
            last_frame_at: clock::NEVER,
            introduced_for: String::new(),
            intro_key: String::new(),
            spectating_now: false,
            manual_viewing: false,
            spectating: false,
            watching: false,
            playing: false,
            tracker: Rc::new(ParticipantTracker::new()),
            commentary: None,
            wall_clock: clock::wall_clock(),
            corner_name: None,
            ai_colour: Rc::new(RefCell::new(None)),
            session: SessionState::default(),
            continuous: false,
        }
    }

    pub fn watching(&self) -> bool {
        self.watching
    }

    pub fn playing(&self) -> bool {
        self.playing
    }

    pub fn tracker(&self) -> &Rc<ParticipantTracker> {
        &self.tracker
    }

    pub fn commentary(&self) -> Option<&RaceCommentary> {
        self.commentary.as_ref()
    }

    pub fn session(&self) -> SessionState {
        self.session
    }

    /// `AiColour = ...`: the AI for Fred's line in a quiet spell, or `None` when the driver has it off.
    pub fn set_ai_colour(&mut self, ask: Option<Box<dyn AiColour>>) {
        *self.ai_colour.borrow_mut() = ask;
    }

    fn has_ai(&self) -> bool {
        self.ai_colour.borrow().is_some()
    }

    fn request_colour(&self) -> Option<Box<dyn AiColour>> {
        self.has_ai().then(|| {
            Box::new(RequestColour {
                ask: self.ai_colour.clone(),
                requests: self.ai_requests.clone(),
                wall_clock: self.wall_clock.clone(),
            }) as Box<dyn AiColour>
        })
    }

    fn corner_name_for_commentary(&self) -> Option<Box<dyn Fn(f32) -> String>> {
        self.corner_name.clone().map(|name| {
            let name: Box<dyn Fn(f32) -> String> = Box::new(move |distance| name(distance));
            name
        })
    }

    fn stop_speech(&mut self) {
        (self.stop_speech)();
    }

    fn suspend_commentary(&mut self) {
        if let Some(commentary) = &mut self.commentary {
            commentary.suspend();
        }
    }

    /// True when this frame belongs to replay viewing, including a paused replay.
    pub fn process(&mut self, t: &TelemetryData, game: &str) -> bool {
        let replay = t.replay.as_ref();
        let active = replay.and_then(|r| r.active);
        let spectating = self.spectating
            && t.viewing_other_car
            && t.game_state == GameState::IngamePlaying
            && active != Some(true);
        let viewing = self.manual_viewing
            || spectating
            || active == Some(true)
            || matches!(
                t.game_state,
                GameState::IngameReplay | GameState::FrontEndReplay
            );
        let code = ReplayGames::code(game);
        self.spectating_now = spectating;
        if code.is_empty()
            || (!viewing && !(self.watching && t.game_state == GameState::IngamePaused))
        {
            if self.watching {
                self.stop();
            }
            return false;
        }

        if self.watching && self.game != game {
            self.stop();
        }
        if !self.watching {
            self.watching = true;
            self.game = game.to_string();
            self.stop_speech();
        }
        self.last_frame_at = clock::ticks((self.wall_clock)());
        self.session = t.session_state;
        let focus = replay.map(|r| r.focus_id.as_str()).unwrap_or_default();
        if self.focus_id != focus {
            self.suspend_commentary();
            self.stop_speech();
            self.review.reset();
            self.focus_id = focus.to_string();
        }
        if self.manual_viewing
            && matches!(
                t.game_state,
                GameState::Exited
                    | GameState::FrontEnd
                    | GameState::IngameRestarting
                    | GameState::IngameInMenuTimeTicking
            )
        {
            self.pause(true);
            return true;
        }
        if self.manual_viewing
            && !spectating
            && (active == Some(false)
                || code == "AMS2" && replay.is_none() && t.game_state == GameState::IngamePlaying)
        {
            // selecting a viewing mode does not turn explicitly live data into replay evidence
            self.pause(true);
            return true;
        }
        let playback = replay.and_then(|r| r.playback_speed);
        if t.game_state == GameState::IngamePaused || playback == Some(0.0) {
            self.pause(true);
            return true;
        }

        let step = self.clock.read(t, (self.wall_clock)());
        self.elapsed.set(self.clock.elapsed_seconds());
        let has_field = replay.map(|r| r.field_available).unwrap_or(code == "AMS2")
            && t.participants.len() >= 2
            && t.track_length >= 100.0;
        let field = Self::field_snapshot(t, has_field);
        if matches!(step.kind, Change::Baseline | Change::Seek)
            || self.commentary.is_none()
            || has_field != self.field_available
        {
            self.field_available = has_field;
            self.reset_observers(&field);
            // The first frame after a pause/scrub is the new baseline. Nothing that happened while we were not
            // observing continuously can be presented as a fresh overtake, race start or finish.
            self.paused = false;
            self.reset_on_resume = false;
            self.playing = false;
            return true;
        }
        if step.kind == Change::Paused {
            self.pause(false);
            return true;
        }
        if step.kind != Change::Advanced {
            self.playing = false;
            return true;
        }
        if self.paused && self.reset_on_resume {
            self.reset_observers(&field);
            self.paused = false;
            self.reset_on_resume = false;
            self.playing = false;
            return true;
        }
        self.paused = false;

        self.playing = true;
        let ai = self.request_colour();
        let corner_name = self.corner_name_for_commentary();
        let tracker = self.tracker.clone();
        let mut spoke = false;
        if let Some(commentary) = &mut self.commentary {
            if ai.is_none() && commentary.ai_colour.is_some() {
                commentary.suspend();
            }
            commentary.ai_colour = ai;
            commentary.corner_name = corner_name;
            if self.field_available {
                tracker.update(&field, commentary);
                commentary.observe(&field);
            }
            spoke = self.field_available && commentary.speak_next();
        }
        let technical = match replay {
            Some(r) => {
                r.vehicle_telemetry_available && r.inputs_available && r.wheel_telemetry_available
            }
            None => code == "AMS2" && !t.viewing_other_car,
        };
        if technical {
            self.review.observe(t, step.seconds);
        } else {
            self.review.reset();
        }
        if !spoke && self.air.is_clear() {
            if let Some(line) = self.review.take() {
                let text = self.responses.random_response(line.persona, line.trigger);
                if !text.is_empty() {
                    self.air.say(&text, line.persona, line.trigger);
                }
            }
        }
        if !self.field_available {
            self.solo.circuit_history_available = !matches!(code, "ACR" | "RBR");
            self.solo.observe(t, self.clock.elapsed_seconds());
        }
        true
    }

    pub fn stop(&mut self) {
        self.suspend_commentary();
        self.commentary = None;
        self.watching = false;
        self.playing = false;
        self.paused = false;
        self.reset_on_resume = false;
        self.clock.reset();
        self.elapsed.set(self.clock.elapsed_seconds());
        self.review.reset();
        self.stop_speech();
        self.focus_id.clear();
        self.solo.reset();
        self.introduced_for.clear();
        self.intro_key.clear();
    }

    /// Also called when a reader has stopped emitting packets; old audio must not continue over frozen pictures.
    pub fn check_feed(&mut self) {
        let now = clock::ticks((self.wall_clock)());
        if self.watching && clock::seconds(now - self.last_frame_at) >= 0.5 {
            self.pause(true);
        }
    }

    fn pause(&mut self, reset_on_resume: bool) {
        if !self.paused {
            self.suspend_commentary();
            self.stop_speech();
            self.review.clear_pending();
            self.solo.suspend(self.clock.elapsed_seconds());
        }
        self.reset_on_resume |= reset_on_resume;
        self.playing = false;
        self.paused = true;
    }

    fn reset_observers(&mut self, field: &TelemetryData) {
        if self
            .commentary
            .as_ref()
            .is_some_and(|c| c.watch_intro_said())
        {
            self.introduced_for = self.intro_key.clone();
        }
        self.intro_key = format!(
            "{}|{}|{}|{:?}",
            self.game, field.track_name, field.track_variation, field.session_state
        );
        let intro = if self.introduced_for == self.intro_key {
            WatchIntro::None
        } else if self.spectating_now {
            WatchIntro::Live
        } else {
            WatchIntro::Replay
        };
        self.suspend_commentary();
        self.stop_speech();
        self.review.reset();
        self.solo.suspend(self.clock.elapsed_seconds());

        let elapsed = self.elapsed.clone();
        let tracker = Rc::new(ParticipantTracker::with_clock(Rc::new(move || elapsed.get())));
        tracker.set_infer_retirement_when_missing(false);
        tracker.start_session(
            field.track_length,
            matches!(
                field.session_state,
                SessionState::Race | SessionState::FormationLap
            ),
        );
        let mut commentary = RaceCommentary::new(
            self.responses.clone(),
            self.air.clone(),
            Box::new(ReplayMode::new_random()),
        );
        commentary.replay_viewing = true;
        commentary.continuous = self.continuous;
        let elapsed = self.elapsed.clone();
        commentary.clock = Box::new(move || elapsed.get());
        commentary.corner_name = self.corner_name_for_commentary();
        commentary.ai_colour = self.request_colour();
        commentary.attach(tracker.clone());
        commentary.start_session(field, &self.game, true, intro);
        // first observation quietly establishes the field, even if already racing/finished
        tracker.update(field, &mut commentary);
        self.tracker = tracker;
        self.commentary = Some(commentary);
    }

    fn field_snapshot(t: &TelemetryData, available: bool) -> TelemetryData {
        let replay = t.replay.as_ref();
        let race_clock = replay.is_some_and(|r| r.race_clock_available);
        let weather = replay.is_none_or(|r| r.weather_available);
        let or_unknown = |value: f32| if weather { value } else { f32::NAN };
        TelemetryData {
            game_state: t.game_state,
            session_state: t.session_state,
            race_state: if t
                .participants
                .iter()
                .any(|p| p.is_active && p.race_state == RaceState::Racing)
            {
                RaceState::Racing
            } else {
                t.race_state
            },
            track_name: t.track_name.clone(),
            track_variation: t.track_variation.clone(),
            track_length: t.track_length,
            num_participants: if available { t.num_participants } else { 0 },
            participants: if available {
                t.participants.clone()
            } else {
                Vec::new()
            },
            // The native event countdown may refer to the live session while a different point is shown in replay.
            // Matching rates do not establish its absolute offset. Until game validation establishes that
            // contract, the race hour and time to the flag are unknown. The independent picture clock still
            // measures gaps/trends and speech budgets.
            laps_in_event: t.laps_in_event,
            session_duration: if race_clock { t.session_duration } else { 0.0 },
            session_time_remaining: if race_clock {
                t.session_time_remaining
            } else {
                0.0
            },
            ambient_temp: or_unknown(t.ambient_temp),
            track_temp: or_unknown(t.track_temp),
            rain_density: or_unknown(t.rain_density),
            wind_speed: or_unknown(t.wind_speed),
            highest_flag: t.highest_flag,
            yellow_flag_state: t.yellow_flag_state,
            player_name: String::new(),
            position: 0,
            viewing_other_car: true,
            ..TelemetryData::default()
        }
    }
}
