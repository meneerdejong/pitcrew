//! Port of `CoachingEngine.cs`: the session-aware coaching engine that analyses telemetry and triggers the coaches'
//! lines. Three personas: Jack (driving coach), Carlo (race engineer and spotter), Fred (commentator). Each is
//! session-type aware (practice, qualifying, race).
//!
//! `Speak`, `CanSpeak` and the switches are in [`super::core`]. What the C# does on timers (`Task.Delay`,
//! `Task.Run`) waits here in a list ([`Deferred`]) on the wall clock and is run by [`CoachingEngine::pump`], which
//! every call into the engine does first; a host with no frames coming in calls it itself.

use std::cell::{Cell, RefCell};
use std::collections::{HashMap, HashSet, VecDeque};
use std::path::PathBuf;
use std::rc::Rc;
use std::sync::{Arc, Mutex, MutexGuard};

use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::coaching::{
    BalanceDetector, BalanceKind, BalancePhase, BatteryFullWatch, BottomingWatch, CarHealth, CarLimit, CarPower, CornerCoach,
    DrivenRatios, FfbClipping, FfbClippingReport, FfbSignalLog, HypercarLockupWatch, RaceAwareness, RaceCar, RaceSpotter, RaceTactics,
    SessionRecall, ShiftWatch, TrackTurn, TrafficPassWatch, WelcomeArg, WelcomeBack, WelcomeFacts, WetAdaptationWatch,
};
use pitcrew_core::experiments::{ExperimentRunner, ExperimentWeek};
use pitcrew_core::fuel_model::FuelModel;
use pitcrew_core::models::{GameState, PitMode, SessionState, TelemetryData};
use pitcrew_core::setup::{BrakeWindow, SetupCapabilityCar, SetupParam, TyreWindow};
use pitcrew_core::strategy::{EngineerSample, RaceEngineer};

use crate::ai::calm_moments::CalmMoments;
use crate::ai::spoken_line_check::SpokenLineCheck;
use crate::ai::AiChatService;
use crate::commentary::{RaceCommentary, WatchIntro};
use crate::logging::app_log::{local_application_data, writable_profile_folder};
use crate::phrases::dotnet::FmtArg;
use crate::phrases::{Background, CarloPhrases, CornerCoachPhrases, CornerCoachVoice, LanguagePackManager, ResponseManager, L};
use crate::race::replay::{ReplayCoachSession, ReplayMode};
use crate::race::stand_ins::{HostCoaching, LiveCoaching};
use crate::race::ParticipantTracker;

use super::carlo::CarloOutput;
use super::commentary::{EngineAir, EnginePhraseBook};
use super::core::{format_or_template, lock, round_to, safe_format, Core, EngineEvent, MapShare, PackAudio, SharedCore};
use super::corner_coach::{corner_name_in, fred_corner_name, WhyLost};
use super::practice::{TIP_THEN_CALM_SECONDS, TREND_PRAISE_SECONDS};
use super::session_watches::WatchLine;
use super::spotter::SpotterCues;
use super::spotter_audio_gate::SpotterAudioGate;
use super::stand_ins::{
    ForceFeedbackProbe, Screenshots, SetupCapabilityService, SetupScreenWatcher, SharedClock, SystemClock, TtsService,
};

const LAP_HISTORY_SIZE: usize = 5;

// Tyre wear thresholds (percentage worn, 0 = new, 100 = gone)
const TYRE_WEAR_WARNING: f32 = 55.0; // approaching the cliff
const TYRE_WEAR_CRITICAL: f32 = 65.0; // at the degradation cliff
const TYRE_WEAR_DANGEROUS: f32 = 80.0; // risk of failure
const TYRE_WEAR_UNEVEN_THRESHOLD: f32 = 10.0; // left-right difference

// Lap consistency thresholds (mean absolute deviation, seconds)
const CONSISTENCY_ALIEN: f32 = 0.10;
const CONSISTENCY_GOOD: f32 = 0.30;
const CONSISTENCY_AVERAGE: f32 = 0.50;
const CONSISTENCY_POOR: f32 = 1.0;

// Coasting gap detection (seconds with neither brake nor throttle)
const COASTING_MODERATE: f32 = 0.60;
/// A lap with this many moments of coasting counts towards the habit; two of the last three such laps make Jack say
/// it.
const COASTING_LAP_MOMENTS: i32 = 3;
const COASTING_SEVERE_MOMENTS: i32 = 5;

/// ~3 seconds at 10 Hz update rate.
const BRAKE_TEMP_SUSTAINED_TICKS: i32 = 30;
/// After how many laps Carlo says something about the balance under way.
const STINT_ADVICE_LAP: i32 = 3;
/// When Carlo says something about tyres or fuel again in the race.
const RACE_STATUS_LAP_INTERVAL: i32 = 3;

/// What the C# starts with `Task.Delay(..).ContinueWith(..)` or `Task.Run`: run by [`CoachingEngine::pump`] when its
/// time on the wall clock has come.
#[derive(Debug, Clone)]
pub(super) enum Deferred {
    /// Jack's opening line of the session, 4.5 s after it started.
    JackIntro,
    /// Carlo's engineer intro, 7.5 s after it started.
    CarloIntro,
    /// Carlo's setup advice 10 s after the car stopped in its box (without the race engineer).
    PitSetupAdvice,
    /// One of Carlo's recommendations, 10, 20 and 30 s after the opening.
    Say { message: String, voice: &'static str, trigger: String },
    /// Carlo asks how the car feels, 3 s after a big hit.
    DamageCheck { damage_before: f32 },
    /// `SpeakWhenClear`: looks every 2 s whether the air is clear.
    WhenClear { voice: &'static str, trigger: &'static str, waited: i32, wait_seconds: i32 },
    /// A line of the proef, waiting for the air (CoachingEngine.Experiment).
    ExperimentLine { text: String, trigger: String, waited: i32 },
}

pub struct CoachingEngine {
    pub(super) core: SharedCore,
    pub(super) map_share: MapShare,
    pub(super) responses: Arc<ResponseManager>,
    pub(super) tts: Arc<dyn TtsService>,
    pub(super) wall: SharedClock,
    pub(super) background: Background,
    seed: Option<i32>,
    timers: Vec<(f64, u64, Deferred)>,
    timer_seq: u64,
    /// `ReplayMode.Shared.Next(n)`.
    pub(super) shared_random: Box<dyn FnMut(i32) -> i32>,
    ai_chat: Option<Arc<AiChatService>>,
    screenshots: Option<Arc<dyn Screenshots>>,

    /// `DriftMode`: the driving warnings, the corner coach and the lap commentary are off (going sideways and
    /// wrecking is the point there). Which of the two says [`Self::destruction_mode`].
    pub drift_mode: bool,
    /// `DestructionMode` (monster trucks): Jack talks about wrecking and stunts, not drifting, and Carlo not about
    /// tyres, fuel and setup.
    pub destruction_mode: bool,
    /// `RallyMode`.
    pub rally_mode: bool,
    /// `ReferenceLapStore.DefaultFolder` (%LOCALAPPDATA%\PitCrew\Reference): where the night's newer car limits are.
    pub reference_folder: Option<PathBuf>,

    // ── CoachingEngine.cs ──
    last_fuel_level: f32,
    fuel_critical_warned: bool,
    tyres_cold_warned: bool,
    tyres_hot_warned: bool,
    pub(super) last_tyre_warning: f64,
    consecutive_lockups: i32,
    last_lockup_warning: f64,
    last_laps_completed: i32,
    damage_warned: bool,
    recent_lap_times: VecDeque<f32>,
    best_lap_for_praise: f32,
    pb_praised_lap: i32,
    pub(super) tyre_window: TyreWindow,
    pub(super) tyre_window_is_default: bool,
    pub(super) session_type: SessionState,
    pub(super) game_name: String,
    pub(super) track_name: String,
    pub(super) track_variation: String,
    pub(super) car_name: String,
    laps_in_event: i32,
    lap_count: i32,
    tyre_wear_last_lap: [f32; 4],
    tyre_wear_per_lap: [f32; 4],
    tyre_wear_samples: i32,
    tyre_wear_warned: bool,
    tyre_wear_uneven_warned: bool,
    last_brake_temp_warning: f64,
    pub(super) brake_window: BrakeWindow,
    brake_temp_critical_warned: bool,
    sustained_brake_temp_front: f32,
    sustained_brake_temp_rear: f32,
    brake_above_critical_ticks: i32,
    coasting_start_time: f32,
    is_coasting: bool,
    coasting_recent_laps: VecDeque<i32>,
    coasting_due: bool,
    coasting_severe: bool,
    coasting_first_lap_done: bool,
    coasting_warned: bool,
    tyre_cliff_warned: bool,
    setup_brake_bias: f32,
    setup_wing_front: f32,
    setup_wing_rear: f32,
    oversteer_warned: bool,
    understeer_warned: bool,
    last_oversteer_warning_lap: i32,
    last_understeer_warning_lap: i32,
    last_lockup_warning_lap: i32,
    last_brake_temp_warning_lap: i32,
    oversteer_improve_acknowledged: bool,
    understeer_improve_acknowledged: bool,
    lockup_improve_acknowledged: bool,
    coasting_improve_acknowledged: bool,
    brake_temp_improve_acknowledged: bool,
    last_oversteer_seen_lap: i32,
    last_understeer_seen_lap: i32,
    last_lockup_seen_lap: i32,
    coasting_this_lap: i32,
    coasting_clean_laps: i32,
    coasting_measured_this_lap: bool,
    coasting_skip_lap: bool,
    fuel_per_lap: f32,
    last_lap_fuel_level: f32,
    fuel_lap_sample_count: i32,
    total_fuel_used_per_lap: f32,
    fuel_pit_needed_warned: bool,
    recent_lockup_detected: bool,
    last_lockup_detection: f64,
    lockup_with_wear_warned: bool,
    stint_sample_count: i32,
    stint_tyre_temp_sum: [f32; 4],
    stint_tyre_temp_left_sum: [f32; 4],
    stint_tyre_temp_center_sum: [f32; 4],
    stint_tyre_temp_right_sum: [f32; 4],
    stint_brake_temp_sum: [f32; 4],
    stint_ride_height_min: [f32; 4],
    pit_setup_advice_given: bool,
    stint_setup_advice_given: bool,
    in_pit_stop: bool,
    rain_density: f32,
    rain_start_warned: bool,
    rain_stop_warned: bool,
    pub(super) last_collision_magnitude: f32,
    last_collision_time: f64,
    last_intro_key: String,
    last_intro_at: f64,
    pub(super) latest_telemetry: Option<Rc<TelemetryData>>,
    fuel_model: FuelModel,
    balance: BalanceDetector,
    last_balance_sample: f64,
    balance_laps: HashMap<String, Vec<i32>>,
    balance_said_lap: HashMap<String, i32>,
    last_race_status_lap: i32,
    race_status_tyres_next: bool,
    broadcast_was: bool,

    // ── Awareness ──
    pub(super) awareness: RaceAwareness,
    pub(super) awareness_texts: Vec<(String, f64)>,
    // ── CalmMoments ──
    pub(super) calm: Option<Arc<CalmMoments>>,
    pub(super) straight_since: Option<f64>,
    pub(super) calm_previous_lap: f32,
    // ── CarHealth ──
    pub(super) car_health: CarHealth,
    pub(super) car_health_on: bool,
    // ── CarLimit, ShiftPoints ──
    pub(super) car_limit: Option<Arc<CarLimit>>,
    pub(super) car_power: Option<Arc<CarPower>>,
    pub(super) gear_ratios: DrivenRatios,
    pub(super) shift_watch: ShiftWatch,
    pub(super) shift_advice_said: bool,
    pub(super) shift_lap: i32,
    pub(super) shift_published_at: f32,
    pub(super) hud_shift_rpm: Vec<f32>,
    // ── Carlo ──
    pub(super) engineer: Option<RaceEngineer<CarloOutput>>,
    pub(super) carlo_phrases: Option<Arc<CarloPhrases>>,
    pub(super) engineer_sample: EngineerSample,
    /// `SetupCapabilities`.
    pub setup_capabilities: Option<Box<dyn SetupCapabilityService>>,
    pub(super) setup_capabilities_revision: i32,
    /// `CarloOverridesPath`: the player's own additions to what a car can adjust.
    pub carlo_overrides_path: PathBuf,
    /// The watcher of the setup screens of AMS2 and RaceRoom (`SetupScreens`).
    pub setup_screens: Option<Box<dyn SetupScreenWatcher>>,
    /// `RaceRoomNames.IsUniqueCarName`: one car of RaceRoom has this name.
    pub race_room_unique_car_name: Option<Box<dyn Fn(&str) -> bool>>,
    pub(super) setup_options_edited: bool,
    pub(super) setup_screen_learned: bool,
    pub(super) setup_screen_car: Option<SetupCapabilityCar>,
    // ── Chat, TalkBack ──
    pub(super) chat_laps: Vec<(i32, f32, bool)>,
    pub(super) chat_rain: VecDeque<(f64, f32)>,
    pub(super) talk_back_tick: Option<Rc<TelemetryData>>,
    pub(super) talk_back_tick_at: f64,
    // ── Commentary ──
    pub(super) commentary: Rc<RefCell<RaceCommentary>>,
    pub(super) participant_tracker: Option<Rc<ParticipantTracker>>,
    // ── CornerCoach ──
    pub(super) jack_evidence:super::jack_evidence::Evidence,
    pub(super) corner_coach: Option<CornerCoach<CornerCoachVoice>>,
    pub(super) brake: super::brake_trainer::TrainerState,
    pub(super) race_tactics: Option<RaceTactics>,
    pub(super) race_cars: Vec<RaceCar>,
    pub(super) race_start_seen: bool,
    pub(super) off_track_laps: HashSet<i32>,
    pub(super) why_lost: WhyLost,
    // ── Experiment ──
    pub(super) experiment_week: Option<ExperimentWeek>,
    pub(super) experiment_joined: bool,
    pub(super) setup_trial: super::setup_test::Trial,
    pub(super) experiment_start_with_b: bool,
    pub(super) experiment: Option<ExperimentRunner>,
    // ── ForceFeedback ──
    pub(super) ffb_clipping: FfbClipping,
    pub(super) ffb_signal: FfbSignalLog,
    pub(super) ffb_report: Option<FfbClippingReport>,
    pub(super) ffb_done: bool,
    /// `ForceFeedbackWheel`: a force feedback wheel is attached; `None` asks the probe once.
    pub force_feedback_wheel: Option<bool>,
    /// `ForceFeedbackDevices.Attached()`.
    pub force_feedback_probe: Option<ForceFeedbackProbe>,
    // ── GameWindows ──
    pub(super) game_tyre_window: Option<[f32; 3]>,
    pub(super) game_brake_window: Option<[f32; 3]>,
    pub(super) brake_window_from_game: Option<BrakeWindow>,
    // ── Heat ──
    pub(super) axle_front: f32,
    pub(super) axle_rear: f32,
    pub(super) axle_hot_since: f64,
    pub(super) axle_hot_warned: bool,
    pub(super) traffic_passes: TrafficPassWatch,
    pub(super) last_traffic_praise: f64,
    pub(super) last_own_moment: f64,
    pub(super) traffic_praise_count: i32,
    // ── Memory ──
    pub(super) recall: Option<SessionRecall>,
    pub(super) carlo_memory_pending: bool,
    pub(super) memory_started_at: f64,
    // ── Practice ──
    pub(super) driven_seconds: f64,
    pub(super) driven_tick: f64,
    pub(super) block_said: bool,
    pub(super) clean_streak: i32,
    pub(super) race_ready_said: bool,
    pub(super) incident_laps: Vec<i32>,
    pub(super) incident_this_lap: bool,
    pub(super) incident_now: bool,
    pub(super) last_incident_at: f64,
    pub(super) spins_this_session: i32,
    pub(super) ninety_active: bool,
    pub(super) ninety_asked_at: f64,
    pub(super) practice_laps: i32,
    pub(super) ninety_asked_lap: i32,
    pub(super) calm_asked_at: f64,
    pub(super) trend_praised_at: f64,
    pub(super) ninety_started_lap: i32,
    pub(super) calmer_asked_at: f64,
    pub(super) ninety_clean: i32,
    pub(super) ninety_said_lap: i32,
    pub(super) ownership_lap: Option<i32>,
    pub(super) ownership_said: bool,
    pub(super) calmer_said: bool,
    pub(super) sharper_said: bool,
    pub(super) previous_bests: Vec<f32>,
    pub(super) session_best: f32,
    pub(super) valid_laps: Vec<f32>,
    pub(super) finished_at: f64,
    // ── Replay ──
    pub(super) replay_coaches: Option<ReplayCoachSession>,
    pub(super) last_replay_speech: Rc<Cell<f64>>,
    pub(super) replay_session: Rc<Cell<SessionState>>,
    pub(super) replay_viewing_override: bool,
    // ── SessionWatches ──
    pub(super) bottoming_watch: BottomingWatch,
    pub(super) wet_watch: WetAdaptationWatch,
    pub(super) hypercar_lockup_watch: HypercarLockupWatch,
    pub(super) battery_full_watch: BatteryFullWatch,
    pub(super) watch_lines: Vec<WatchLine>,
    // ── Spotter ──
    pub(super) spotter: RaceSpotter,
    pub(super) spotter_audio: SpotterAudioGate,
    pub(super) spotter_cues: Option<SpotterCues>,
    pub(super) spotter_cues_share: Rc<RefCell<Option<SpotterCues>>>,
    pub(super) spotter_clips_for: String,
    pub(super) spotter_live: bool,
    pub(super) spotter_field_noted: bool,
    // ── Stunts ──
    pub(super) rally_sector_deltas: Vec<f32>,
}

impl CoachingEngine {
    /// `new CoachingEngine(responseManager, ttsService)`: the computer's clock, and random numbers as
    /// `ReplayMode.NewRandom()` gives them.
    pub fn new<T: TtsService + 'static>(responses: Arc<ResponseManager>, tts: Arc<T>) -> Self {
        Self::with(responses, tts, Arc::new(SystemClock), None)
    }

    /// With the wall clock and, for a run that must come out the same every time, the seed of every random number.
    pub fn with<T: TtsService + 'static>(responses: Arc<ResponseManager>, tts: Arc<T>, wall: SharedClock, seed: Option<i32>) -> Self {
        let tts: Arc<dyn TtsService> = tts;
        let random = |seed: Option<i32>| seed.map_or_else(ReplayMode::new_random, DotNetRandom::new);
        let core: SharedCore = Arc::new(Mutex::new(Core::new(responses.clone(), tts.clone(), wall.clone(), random(seed))));
        let map_share: MapShare = Arc::new(Mutex::new(None));
        // Fred names corners the way Jack does (his map, with real names like "La Source"); the old layout is the
        // fallback.
        let mut commentary = RaceCommentary::new(
            Rc::new(EnginePhraseBook { responses: responses.clone() }),
            Rc::new(EngineAir { core: core.clone() }),
            Box::new(random(seed)),
        );
        let map = map_share.clone();
        commentary.corner_name = Some(Box::new(move |d| {
            let map = map.lock().unwrap_or_else(std::sync::PoisonError::into_inner).clone();
            corner_name_in(map.as_ref(), d).unwrap_or_else(|| fred_corner_name(map.as_ref(), d))
        }));
        let clock = wall.clone();
        commentary.clock = Box::new(move || clock.now());
        let mut shared = seed.map(DotNetRandom::new);
        CoachingEngine {
            core,
            map_share,
            responses,
            tts,
            wall,
            background: Background::threads(),
            seed,
            timers: Vec::new(),
            timer_seq: 0,
            shared_random: Box::new(move |n| match shared.as_mut() {
                Some(random) => random.next_max(n),
                None => ReplayMode::with_shared(|random| random.next_max(n)),
            }),
            ai_chat: None,
            screenshots: None,
            drift_mode: false,
            destruction_mode: false,
            rally_mode: false,
            reference_folder: Some(local_application_data().join("PitCrew").join("Reference")),
            last_fuel_level: 1.0,
            fuel_critical_warned: false,
            tyres_cold_warned: false,
            tyres_hot_warned: false,
            last_tyre_warning: f64::NEG_INFINITY,
            consecutive_lockups: 0,
            last_lockup_warning: f64::NEG_INFINITY,
            last_laps_completed: 0,
            damage_warned: false,
            recent_lap_times: VecDeque::new(),
            best_lap_for_praise: 0.0,
            pb_praised_lap: -1,
            tyre_window: TyreWindow::DEFAULT,
            tyre_window_is_default: true,
            session_type: SessionState::default(),
            game_name: String::new(),
            track_name: String::new(),
            track_variation: String::new(),
            car_name: String::new(),
            laps_in_event: 0,
            lap_count: 0,
            tyre_wear_last_lap: [0.0; 4],
            tyre_wear_per_lap: [0.0; 4],
            tyre_wear_samples: 0,
            tyre_wear_warned: false,
            tyre_wear_uneven_warned: false,
            last_brake_temp_warning: f64::NEG_INFINITY,
            brake_window: BrakeWindow::STEEL,
            brake_temp_critical_warned: false,
            sustained_brake_temp_front: 0.0,
            sustained_brake_temp_rear: 0.0,
            brake_above_critical_ticks: 0,
            coasting_start_time: 0.0,
            is_coasting: false,
            coasting_recent_laps: VecDeque::new(),
            coasting_due: false,
            coasting_severe: false,
            coasting_first_lap_done: false,
            coasting_warned: false,
            tyre_cliff_warned: false,
            setup_brake_bias: 0.0,
            setup_wing_front: 0.0,
            setup_wing_rear: 0.0,
            oversteer_warned: false,
            understeer_warned: false,
            last_oversteer_warning_lap: 0,
            last_understeer_warning_lap: 0,
            last_lockup_warning_lap: 0,
            last_brake_temp_warning_lap: 0,
            oversteer_improve_acknowledged: false,
            understeer_improve_acknowledged: false,
            lockup_improve_acknowledged: false,
            coasting_improve_acknowledged: false,
            brake_temp_improve_acknowledged: false,
            last_oversteer_seen_lap: 0,
            last_understeer_seen_lap: 0,
            last_lockup_seen_lap: 0,
            coasting_this_lap: 0,
            coasting_clean_laps: 0,
            coasting_measured_this_lap: false,
            coasting_skip_lap: false,
            fuel_per_lap: 0.0,
            last_lap_fuel_level: 0.0,
            fuel_lap_sample_count: 0,
            total_fuel_used_per_lap: 0.0,
            fuel_pit_needed_warned: false,
            recent_lockup_detected: false,
            last_lockup_detection: f64::NEG_INFINITY,
            lockup_with_wear_warned: false,
            stint_sample_count: 0,
            stint_tyre_temp_sum: [0.0; 4],
            stint_tyre_temp_left_sum: [0.0; 4],
            stint_tyre_temp_center_sum: [0.0; 4],
            stint_tyre_temp_right_sum: [0.0; 4],
            stint_brake_temp_sum: [0.0; 4],
            stint_ride_height_min: [f32::MAX; 4],
            pit_setup_advice_given: false,
            stint_setup_advice_given: false,
            in_pit_stop: false,
            rain_density: 0.0,
            rain_start_warned: false,
            rain_stop_warned: false,
            last_collision_magnitude: 0.0,
            last_collision_time: f64::NEG_INFINITY,
            last_intro_key: String::new(),
            last_intro_at: f64::NEG_INFINITY,
            latest_telemetry: None,
            fuel_model: FuelModel::new(),
            balance: BalanceDetector::new(),
            last_balance_sample: f64::NEG_INFINITY,
            balance_laps: HashMap::new(),
            balance_said_lap: HashMap::new(),
            last_race_status_lap: -99,
            race_status_tyres_next: false,
            broadcast_was: false,
            awareness: RaceAwareness::new(),
            awareness_texts: Vec::new(),
            calm: None,
            straight_since: None,
            calm_previous_lap: 0.0,
            car_health: CarHealth::new(),
            car_health_on: false,
            car_limit: None,
            car_power: None,
            gear_ratios: DrivenRatios::new(),
            shift_watch: ShiftWatch::new(),
            shift_advice_said: false,
            shift_lap: -1,
            shift_published_at: f32::NEG_INFINITY,
            hud_shift_rpm: Vec::new(),
            engineer: None,
            carlo_phrases: None,
            engineer_sample: EngineerSample::default(),
            setup_capabilities: None,
            setup_capabilities_revision: 0,
            carlo_overrides_path: writable_profile_folder().join("carlo_setup_overrides.json"),
            setup_screens: None,
            race_room_unique_car_name: None,
            setup_options_edited: false,
            setup_screen_learned: false,
            setup_screen_car: None,
            chat_laps: Vec::new(),
            chat_rain: VecDeque::new(),
            talk_back_tick: None,
            talk_back_tick_at: f64::NEG_INFINITY,
            commentary: Rc::new(RefCell::new(commentary)),
            participant_tracker: None,
            jack_evidence:Default::default(),
            corner_coach: None,
            brake: Default::default(),
            race_tactics: None,
            race_cars: Vec::new(),
            race_start_seen: false,
            off_track_laps: HashSet::new(),
            why_lost: Arc::new(Mutex::new(HashMap::new())),
            experiment_week: None,
            experiment_joined: false,
            setup_trial: Default::default(),
            experiment_start_with_b: false,
            experiment: None,
            ffb_clipping: FfbClipping::new(),
            ffb_signal: FfbSignalLog::default(),
            ffb_report: None,
            ffb_done: false,
            force_feedback_wheel: None,
            force_feedback_probe: None,
            game_tyre_window: None,
            game_brake_window: None,
            brake_window_from_game: None,
            axle_front: 0.0,
            axle_rear: 0.0,
            axle_hot_since: f64::NEG_INFINITY,
            axle_hot_warned: false,
            traffic_passes: TrafficPassWatch::new(),
            last_traffic_praise: f64::NEG_INFINITY,
            last_own_moment: f64::NEG_INFINITY,
            traffic_praise_count: 0,
            recall: None,
            carlo_memory_pending: false,
            memory_started_at: f64::NAN,
            driven_seconds: 0.0,
            driven_tick: f64::NAN,
            block_said: false,
            clean_streak: 0,
            race_ready_said: false,
            incident_laps: Vec::new(),
            incident_this_lap: false,
            incident_now: false,
            last_incident_at: f64::NEG_INFINITY,
            spins_this_session: 0,
            ninety_active: false,
            ninety_asked_at: f64::NAN,
            practice_laps: 0,
            ninety_asked_lap: 0,
            calm_asked_at: f64::NEG_INFINITY,
            trend_praised_at: f64::NEG_INFINITY,
            ninety_started_lap: 0,
            calmer_asked_at: f64::NAN,
            ninety_clean: 0,
            ninety_said_lap: -100,
            ownership_lap: None,
            ownership_said: false,
            calmer_said: false,
            sharper_said: false,
            previous_bests: Vec::new(),
            session_best: f32::MAX,
            valid_laps: Vec::new(),
            finished_at: f64::NAN,
            replay_coaches: None,
            last_replay_speech: Rc::new(Cell::new(f64::NEG_INFINITY)),
            replay_session: Rc::new(Cell::new(SessionState::default())),
            replay_viewing_override: false,
            bottoming_watch: BottomingWatch::new(),
            wet_watch: WetAdaptationWatch::new(),
            hypercar_lockup_watch: HypercarLockupWatch::new(),
            battery_full_watch: BatteryFullWatch::new(),
            watch_lines: Vec::new(),
            spotter: RaceSpotter::new(),
            spotter_audio: SpotterAudioGate::new(),
            spotter_cues: None,
            spotter_cues_share: Rc::new(RefCell::new(None)),
            spotter_clips_for: String::new(),
            spotter_live: false,
            spotter_field_noted: false,
            rally_sector_deltas: Vec::new(),
        }
    }

    // ── The core, shortly ──

    pub(super) fn core(&self) -> MutexGuard<'_, Core> {
        lock(&self.core)
    }

    /// Random numbers for a part made later: the engine's seed, or as `ReplayMode.NewRandom()` gives them.
    pub(super) fn new_random(&self) -> DotNetRandom {
        self.seed.map_or_else(ReplayMode::new_random, DotNetRandom::new)
    }

    /// `_responseManager.GetRandomResponse`.
    pub(super) fn response(&self, coach: &str, trigger: &str) -> String {
        self.responses.get_random_response(coach, trigger)
    }

    pub(super) fn can_speak(&self, message_type: &str) -> bool {
        self.core().can_speak(message_type)
    }

    pub(super) fn speak(&self, message: &str, voice: &str, message_type: &str) -> bool {
        self.core().speak(message, voice, message_type, false)
    }

    pub(super) fn awareness_log(&self, line: String) {
        self.core().awareness(line);
    }

    pub(super) fn sync_log(&self, line: String) {
        self.core().sync_log(line);
    }

    pub(super) fn wall_now(&self) -> f64 {
        self.wall.now()
    }

    pub(super) fn speech_now(&self) -> f64 {
        self.core().speech_now()
    }

    /// `PracticeNow`, `SpotterClock`: the coaches' clock in seconds.
    pub(super) fn coach_now(&self) -> f64 {
        self.core().coach_now()
    }

    pub(super) fn race_tip_at(&self) -> f64 {
        self.core().race_tip_at
    }

    // ── The public surface of CoachingEngine.cs ──

    /// The events raised since the last call (the C# `OnCoachMessage`, `OnAwareness`, `OnSpotter` and the others),
    /// in order.
    pub fn take_events(&mut self) -> Vec<EngineEvent> {
        self.core().take_events()
    }

    /// `SpeechClock`: the clock of the gaps between spoken lines. A replay sets it to the time of its rows, so the
    /// gaps are the ones a driver would get; live it is the wall clock.
    pub fn set_speech_clock(&mut self, clock: Option<Box<dyn Fn() -> f64 + Send>>) {
        self.core().speech_clock = clock;
    }

    /// `CornerClock`: the clock for planning speech (seconds). By default the real time; a simulation that plays
    /// faster than real gives the game time here.
    pub fn set_corner_clock(&mut self, clock: Option<Box<dyn Fn() -> f32 + Send>>) {
        self.core().corner_clock = clock;
    }

    /// How the engine does work off the caller's thread (the spotter's clips, the screenshot question to the AI).
    pub fn set_background(&mut self, background: Background) {
        self.background = background;
    }

    /// `SetLanguagePackManager`: when set, static coaching messages use pre-recorded audio if available.
    pub fn set_language_pack_manager(&mut self, manager: Arc<Mutex<LanguagePackManager>>) {
        let (language, audio) = (manager.clone(), manager);
        self.core().pack_audio = Some(PackAudio {
            current_language: Box::new(move || lock_pack(&language).current_language().to_string()),
            audio_path: Box::new(move |coach, trigger, variant| {
                lock_pack(&audio).get_audio_path(coach, trigger, variant).map(|p| p.to_path_buf())
            }),
        });
    }

    /// `SetAiServices`: the AI and screenshot services for multimodal coaching.
    pub fn set_ai_services(&mut self, ai_chat: Arc<AiChatService>, screenshots: Arc<dyn Screenshots>) {
        self.ai_chat = Some(ai_chat);
        self.screenshots = Some(screenshots);
    }

    pub fn tts_enabled(&self) -> bool {
        self.core().tts_enabled
    }

    pub fn set_tts_enabled(&mut self, on: bool) {
        self.core().tts_enabled = on;
    }

    /// The player's chosen display name, for Fred (empty: the game's driver name).
    pub fn player_spoken_name(&self) -> String {
        self.commentary.borrow().player_spoken_name.clone()
    }

    pub fn set_player_spoken_name(&mut self, name: &str) {
        self.commentary.borrow_mut().player_spoken_name = name.to_string();
    }

    // Per-persona toggles (Coaches tab). Jack and Carlo off with Fred on is commentary mode.
    pub fn jack_enabled(&self) -> bool {
        self.core().jack_enabled
    }

    pub fn set_jack_enabled(&mut self, on: bool) {
        self.core().jack_enabled = on;
        self.update_broadcast_mode();
    }

    pub fn carlo_enabled(&self) -> bool {
        self.core().carlo_enabled
    }

    pub fn set_carlo_enabled(&mut self, on: bool) {
        self.core().carlo_enabled = on;
        self.update_broadcast_mode();
    }

    pub fn fred_enabled(&self) -> bool {
        self.core().fred_enabled
    }

    pub fn set_fred_enabled(&mut self, on: bool) {
        self.core().fred_enabled = on;
        self.update_broadcast_mode();
    }

    /// Commentary mode: Fred's race commentary goes on as a running story, and watching another car live counts as
    /// watching a replay. It is on when Jack and Carlo are switched off in the Coaches tab and Fred is on.
    pub fn broadcast_mode(&self) -> bool {
        let core = self.core();
        core.fred_enabled && !core.jack_enabled && !core.carlo_enabled
    }

    fn update_broadcast_mode(&mut self) {
        let on = self.broadcast_mode();
        if on == self.broadcast_was {
            return;
        }
        self.broadcast_was = on;
        self.commentary.borrow_mut().continuous = on;
        if let Some(replay) = self.replay_coaches.as_mut() {
            replay.continuous = on;
        }
    }

    /// Set frequency for a coach in a specific session type (0 = silent, 100 = always). The key is the coach and the
    /// session, e.g. "Jack" and "Practice", "Fred" and "Race".
    pub fn set_session_frequency(&mut self, coach: &str, session_key: &str, freq: i32) {
        self.core().session_frequency.insert(format!("{coach}_{session_key}"), freq.clamp(0, 100));
    }

    /// Get frequency for a coach in a specific session type (default 100).
    pub fn get_session_frequency(&self, coach: &str, session_key: &str) -> i32 {
        self.core().frequency(coach, session_key)
    }

    /// Fuel per lap (a share of the tank), for external consumers.
    pub fn fuel_per_lap(&self) -> f32 {
        self.fuel_per_lap
    }

    /// Tyre wear per lap, for external consumers.
    pub fn tyre_wear_per_lap(&self) -> &[f32; 4] {
        &self.tyre_wear_per_lap
    }

    /// Speak the start-up message.
    pub fn speak_startup(&mut self) {
        let message = self.response("Jack", "startup");
        if !message.is_empty() {
            self.speak(&message, "Jack", "startup");
        }
    }

    /// Jack's welcome at start-up: a returning player by name, with a suggestion from last time; the first-time line
    /// ("startup") when nothing was driven yet.
    pub fn speak_welcome(&mut self, facts: Option<&WelcomeFacts>) {
        let now = self.wall_now();
        let mut parts: Vec<String> = Vec::new();
        let lines = facts.map(|f| WelcomeBack::lines(f, now)).unwrap_or_default();
        if facts.is_some_and(|f| f.sessions > 0) {
            for line in &lines {
                let template = self.response("Jack", &line.trigger);
                if template.is_empty() {
                    continue;
                }
                let args: Vec<FmtArg> = line
                    .args
                    .iter()
                    .map(|a| match a {
                        WelcomeArg::Turn(turn) => CornerCoachPhrases::short_name(turn).into(),
                        WelcomeArg::Text(text) => text.as_str().into(),
                        WelcomeArg::Int(n) => n.to_string().into(),
                    })
                    .collect();
                if let Some(text) = safe_format(&template, &args).filter(|t| !t.is_empty()) {
                    parts.push(text);
                }
            }
        }
        let what = match facts {
            None => "first time".to_string(),
            Some(f) => format!(
                "{} sessions, last at {}, {}",
                f.sessions,
                f.track,
                lines.iter().map(|l| l.trigger.as_str()).collect::<Vec<_>>().join("+")
            ),
        };
        self.sync_log(format!("Welcome: {what}"));
        if parts.is_empty() {
            self.speak_startup();
            return;
        }
        self.speak(&parts.join(" "), "Jack", "startup");
    }

    // ── Timers ──

    /// `Task.Delay(seconds)` and then the work.
    pub(super) fn defer(&mut self, seconds: f64, what: Deferred) {
        let due = self.wall_now() + seconds;
        self.timer_seq += 1;
        self.timers.push((due, self.timer_seq, what));
    }

    /// Runs what was put off until now (see [`Deferred`]). Every call into the engine does this first; call it from
    /// a timer when no frames come in.
    pub fn pump(&mut self) {
        // Bounded: a deferred line that keeps waiting puts itself back with a later time.
        for _ in 0..1024 {
            let now = self.wall_now();
            let mut next: Option<usize> = None;
            for (i, (due, seq, _)) in self.timers.iter().enumerate() {
                if *due <= now && next.is_none_or(|n| (*due, *seq) < (self.timers[n].0, self.timers[n].1)) {
                    next = Some(i);
                }
            }
            let Some(index) = next else {
                return;
            };
            let (_, _, what) = self.timers.remove(index);
            self.run_deferred(what);
        }
    }

    fn run_deferred(&mut self, what: Deferred) {
        self.sync();
        match what {
            Deferred::JackIntro => {
                // With a proef running, Jack opens with the proef instead
                if self.say_experiment_intro() {
                    return;
                }
                let trigger = if self.destruction_mode {
                    "destruction_intro"
                } else if self.drift_mode {
                    "drift_intro"
                } else if self.rally_mode {
                    "rally_intro"
                } else {
                    match self.session_type {
                        SessionState::Practice => "session_intro_practice",
                        SessionState::Qualify => "session_intro_qualify",
                        // RaceRoom opens a race with a formation lap as its own session state: that is the race
                        SessionState::Race | SessionState::FormationLap => "session_intro_race",
                        SessionState::TimeAttack => "session_intro_timetrial",
                        _ => "session_intro_practice",
                    }
                };
                self.core().say_line("Jack", trigger);
            }
            Deferred::CarloIntro => {
                // On a stage no "tyres, fuel and balance in a few laps".
                let trigger = if self.destruction_mode {
                    "destruction_intro_engineer"
                } else if self.rally_mode {
                    "rally_intro_engineer"
                } else {
                    "session_intro_engineer"
                };
                self.core().say_line("Carlo", trigger);
            }
            Deferred::PitSetupAdvice => self.generate_setup_advice(true),
            Deferred::Say { message, voice, trigger } => {
                self.speak(&message, voice, &trigger);
            }
            Deferred::DamageCheck { damage_before } => {
                let grew = self.latest_telemetry.as_ref().is_some_and(|now| damage_total(now) > damage_before + 0.01);
                if grew {
                    let msg = self.response("Carlo", "collision_damage_check");
                    if !msg.is_empty() && self.can_speak("collision_damage_check") {
                        self.speak(&msg, "Carlo", "collision_damage_check");
                    }
                }
            }
            Deferred::WhenClear { voice, trigger, waited, wait_seconds } => {
                if self.can_speak(trigger) {
                    self.core().say_line(voice, trigger);
                } else if waited + 2 <= wait_seconds {
                    self.defer(2.0, Deferred::WhenClear { voice, trigger, waited: waited + 2, wait_seconds });
                }
            }
            Deferred::ExperimentLine { text, trigger, waited } => self.experiment_line_due(text, trigger, waited),
        }
    }

    // ── The session ──

    /// Called when a new session starts.
    pub fn on_session_start(&mut self, t: &TelemetryData, game_name: &str) {
        self.pump();
        // Reset all state
        self.reset_state();
        self.brake_window = BrakeWindow::for_class(game_name, &t.car_class);
        self.reset_game_windows();
        self.reset_ffb_clipping();
        self.reset_brake_trainer();
        self.awareness.reset();
        self.reset_spotter(t);
        self.reset_session_watches(game_name, &t.car_class);
        self.reset_car_health(game_name);
        self.reset_heat_and_traffic();
        self.reset_practice();
        self.reset_memory();
        self.reset_talk_back();

        // Store session context
        self.session_type = t.session_state;
        self.game_name = game_name.to_string();
        self.track_name = t.track_name.clone();
        self.track_variation = t.track_variation.clone();
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_track_name(&t.track_name);
            coach.set_track_variation(&t.track_variation);
        }
        self.car_name = t.car_name.clone();
        {
            let mut core = self.core();
            core.session_type = t.session_state;
            core.is_kart = Self::is_kart(&t.car_class);
            core.single_gear = t.num_gears == 1;
        }
        self.laps_in_event = t.laps_in_event as i32;
        self.rain_density = t.rain_density;
        self.last_lap_fuel_level = t.fuel_level;

        // The same session again within a minute and a half (BeamNG loading a map ends and starts its ride a few
        // times): no new intros. Fred's welcome too.
        let intro_key = format!(
            "{game_name}|{}|{}|{:?}|{}|{}|{}",
            t.track_name,
            t.car_name,
            t.session_state,
            bool_text(self.drift_mode),
            bool_text(self.destruction_mode),
            bool_text(self.rally_mode)
        );
        let now = self.wall_now();
        let repeat_intro = intro_key == self.last_intro_key && now - self.last_intro_at < 90.0;
        self.last_intro_key = intro_key;
        self.last_intro_at = now;

        // Jack: the corner coach starts measuring at once; the map and the history follow.
        self.start_corner_coach(t);
        // What this car holds in this game, for Jack, and where its tyres work, for Carlo (CoachingEngine.CarLimit)
        self.adopt_car_limit(t, game_name);
        // The proef of the week, when the driver joined it and this session can run it (CoachingEngine.Experiment)
        self.start_experiment(t);

        // Carlo: fuel, setup and strategy for this session.
        self.start_race_engineer(t, game_name);
        self.sync();

        // Fred opens the broadcast (RaceCommentary).
        self.commentary.borrow_mut().start_session(t, game_name, repeat_intro, WatchIntro::None);

        if repeat_intro {
            return;
        }

        // Jack: session-type specific opening (4.5 s)
        self.defer(4.5, Deferred::JackIntro);

        // Carlo: engineer intro (7.5 s, after Jack). In the race he says the race plan instead (RaceEngineer).
        if self.engineer.is_some() && matches!(self.session_type, SessionState::Race | SessionState::FormationLap) {
            return;
        }
        self.defer(7.5, Deferred::CarloIntro);
    }

    /// Called when setup data is captured (first frame with speed > 5): Carlo analyses and comments on the setup.
    pub fn on_setup_received(
        &mut self,
        brake_bias: f32,
        tyre_pressure: &[f32],
        wing_front: f32,
        wing_rear: f32,
        anti_lock: i32,
        traction_control: i32,
    ) {
        self.pump();
        self.setup_brake_bias = brake_bias;
        self.setup_wing_front = wing_front;
        self.setup_wing_rear = wing_rear;
        let pressure = |wheel: usize| tyre_pressure.get(wheel).copied().unwrap_or(0.0);

        // Carlo comments on the setup, not in the race: there the race plan goes first.
        let race = matches!(self.session_type, SessionState::Race | SessionState::FormationLap);
        // A monster truck in the destruction mode has no brake bias or tyre pressures worth talking about
        if !self.carlo_enabled() || race || self.destruction_mode || !self.can_speak("setup_analysis") {
            return;
        }
        // Only a text whose values the game gave: AMS2 reports -1 for anti-lock and traction control it does not
        // expose, and Carlo said "anti-lock at level -1, traction control at -1".
        let known = |i: u32| match i {
            0 => brake_bias > 0.0,
            1 | 2 => wing_front != 0.0 || wing_rear != 0.0,
            3 => anti_lock >= 0,
            4 => traction_control >= 0,
            _ => pressure(i as usize - 5) > 0.0,
        };
        let mut setup_template: Option<String> = None;
        for _attempt in 0..12 {
            let candidate = self.response("Carlo", "setup_analysis");
            if candidate.is_empty() {
                break;
            }
            // every `{` followed by a digit (the regex \{(\d))
            let chars: Vec<char> = candidate.chars().collect();
            let all_known = chars
                .windows(2)
                .filter(|w| w[0] == '{' && crate::phrases::dotnet::is_digit(w[1]))
                .all(|w| w[1].to_digit(10).is_none_or(known));
            if all_known {
                setup_template = Some(candidate);
                break;
            }
        }
        let Some(template) = setup_template else {
            return;
        };
        // All nine values, in the order the texts call them. Rounded as a driver reads them.
        let setup_msg = safe_format(
            &template,
            &[
                round_to(f64::from(brake_bias * 100.0), 1).into(),
                round_to(f64::from(wing_front), 1).into(),
                round_to(f64::from(wing_rear), 1).into(),
                anti_lock.into(),
                traction_control.into(),
                spoken_pressure(pressure(0)).into(),
                spoken_pressure(pressure(1)).into(),
                spoken_pressure(pressure(2)).into(),
                spoken_pressure(pressure(3)).into(),
            ],
        );
        if let Some(message) = setup_msg {
            self.speak(&message, "Carlo", "setup_analysis");
        }
    }

    /// Called when a lap is completed.
    pub fn on_lap_completed(&mut self, lap_time: f32, best_lap_time: f32, lap_number: i32, is_valid: bool) {
        self.pump();
        self.sync();
        self.lap_completed(lap_time, best_lap_time, lap_number, is_valid);
        self.sync();
        self.pump();
    }

    fn lap_completed(&mut self, lap_time: f32, best_lap_time: f32, lap_number: i32, is_valid: bool) {
        // Invalid laps too: the race coach counts laps (last laps, gaps).
        if lap_time > 0.0 && !self.drift_mode {
            self.corner_coach_lap_completed(lap_time, best_lap_time, is_valid, lap_number);
        }
        self.chat_lap_completed(lap_time, lap_number, is_valid); // for the talk-back questions about laps
        self.calm_lap_completed(lap_time, best_lap_time, lap_number, is_valid); // Jack's AI line for a calm moment
        self.practice_lap_completed(lap_time, lap_number, is_valid);
        self.coasting_lap_done(lap_number);

        if !is_valid || lap_time <= 0.0 || self.drift_mode {
            return;
        }

        self.lap_count = lap_number;

        // Track lap times for consistency. A lap with an off or a big moment says nothing about how consistent you
        // are. LapsCompleted was lapNumber - 1 while that lap was driven.
        let spoiled = self.off_track_laps.contains(&(lap_number - 1));
        if !spoiled {
            self.recent_lap_times.push_back(lap_time);
        }
        while self.recent_lap_times.len() > LAP_HISTORY_SIZE {
            self.recent_lap_times.pop_front();
        }

        // Personal best?
        let is_pb = lap_time <= best_lap_time || best_lap_time <= 0.0;

        // Fred names an improvement outside the race; in the race he reports the fastest lap of the field.
        self.commentary.borrow_mut().on_player_lap(lap_time, is_pb);

        // Jack's compliment for a new personal best outside the race.
        let technique = matches!(
            self.session_type,
            SessionState::Practice | SessionState::Test | SessionState::Qualify | SessionState::TimeAttack
        );
        let best_before = self.best_lap_for_praise;
        self.best_lap_for_praise = if best_before <= 0.0 { lap_time } else { best_before.min(lap_time) };
        let quicker = technique && best_before > 0.0 && lap_time < best_before - 0.15;
        // A lap that beats every earlier session here has Jack's memory line instead
        if quicker && self.corner_coach.as_ref().is_some_and(|c| c.last_lap_beat_memory()) {
            self.pb_praised_lap = lap_number;
        } else if quicker {
            self.pb_praised_lap = lap_number;
            self.speak_when_clear("Jack", "personal_best", 24);
        }

        // Not in a race: there Jack's own race lines cover it, and a verdict on the spread of the laps is a lesson.
        if !self.racing_now() && !is_pb && self.recent_lap_times.len() >= 3 && lap_number % 3 == 0 && lap_number != self.pb_praised_lap {
            self.consistency_verdict(lap_number);
        }

        // Fuel tracking per lap (Carlo)
        if self.last_lap_fuel_level > 0.0 && self.last_lap_fuel_level > self.last_fuel_level {
            // We started a new stint (refuelled), reset
            self.fuel_lap_sample_count = 0;
            self.total_fuel_used_per_lap = 0.0;
        }

        // Carlo's role depends on the session. Outside the race it is about the setup, and the race engineer gives
        // that advice when you can do something with it. In the race you want to know how the tyres and the fuel are.
        let carlo = self.carlo_enabled();
        if carlo && self.session_type != SessionState::Race && self.engineer.is_none() {
            if !self.stint_setup_advice_given && lap_number >= STINT_ADVICE_LAP && self.stint_sample_count >= 200 {
                self.generate_setup_advice(false);
            }
        } else if carlo && self.session_type == SessionState::Race {
            if let Some(latest) = self.latest_telemetry.clone() {
                self.give_race_status(&latest, lap_number);
            }
        }

        // Positive feedback: check if earlier issues have been resolved
        self.check_positive_feedback(lap_number, best_lap_time);

        self.last_laps_completed = lap_number;
    }

    /// Jack on the spread of the laps, every three laps.
    fn consistency_verdict(&mut self, lap_number: i32) {
        // A lap with a mistake (2%+ off the best of the window) is not a consistency question, the mistake lines
        // cover it.
        let all: Vec<f32> = self.recent_lap_times.iter().copied().collect();
        let fastest = all.iter().copied().fold(f32::MAX, f32::min);
        let times: Vec<f32> = all.iter().copied().filter(|&t| t <= fastest * 1.02).collect();
        // Fewer than three comparable laps (a standing start among them, a mistake): nothing to say yet.
        if times.len() < 3 {
            return;
        }
        let avg_time = average(&times);
        let deviations: Vec<f32> = times.iter().map(|t| (t - avg_time).abs()).collect();
        let variance = average(&deviations);

        let race_tips_best_lap = self.race_tactics.as_ref().is_some_and(|t| t.best_lap_just_said());
        let practice_now = self.coach_now();
        // A step forward (the last two laps clearly faster than everything before) is not "too much variation".
        // Every clean lap faster than the one before is progress, not scatter.
        let trigger = if self.improved_recently() || times.windows(2).all(|p| p[1] < p[0] - 0.1) {
            // "Best lap of your race so far" was just said for this lap: "nice progress" in the same breath says it
            // twice
            if race_tips_best_lap {
                return;
            }
            if practice_now - self.trend_praised_at < TREND_PRAISE_SECONDS {
                return;
            }
            "lap_time_improving"
        } else if variance < CONSISTENCY_ALIEN {
            "lap_consistency_alien"
        } else if variance < CONSISTENCY_GOOD {
            "lap_consistency_good"
        } else if variance < CONSISTENCY_AVERAGE {
            "lap_consistency_ok"
        } else if variance < CONSISTENCY_POOR {
            "lap_consistency_poor"
        } else {
            "lap_consistency_very_poor"
        };

        // Praise for consistency waits for three laps in a row without an off.
        let praise = matches!(trigger, "lap_consistency_alien" | "lap_consistency_good" | "lap_consistency_ok");
        if praise && (1..=3).any(|back| self.off_track_laps.contains(&(lap_number - back))) {
            return;
        }

        // "Calm down" right after a tip to push a corner contradicts it; the tip is the more useful of the two
        let calming = matches!(trigger, "lap_consistency_poor" | "lap_consistency_very_poor");
        if calming && practice_now - self.race_tip_at() < TIP_THEN_CALM_SECONDS {
            return;
        }
        let message = self.response("Jack", trigger);
        if !message.is_empty() && self.can_speak(trigger) && self.speak(&message, "Jack", trigger) {
            if calming {
                self.calm_asked_at = practice_now;
            }
            if trigger == "lap_time_improving" {
                self.trend_praised_at = practice_now;
            }
        }
    }

    /// One "that is better" line: the line, the air, said.
    fn praise(&mut self, coach: &str, trigger: &str) -> bool {
        let msg = self.response(coach, trigger);
        if !msg.is_empty() && self.can_speak(trigger) {
            self.speak(&msg, coach, trigger);
            return true;
        }
        false
    }

    /// Checks if the driver has improved after earlier warnings. Called once per lap completion. If a warning was
    /// given N laps ago and the issue has not recurred, praise the improvement.
    fn check_positive_feedback(&mut self, lap_number: i32, best_lap_time: f32) {
        const IMPROVE_LAP_GAP: i32 = 3; // laps without issue = improvement acknowledged

        // Jack: oversteer improved
        if self.last_oversteer_warning_lap > 0
            && !self.oversteer_improve_acknowledged
            && lap_number - self.last_oversteer_warning_lap.max(self.last_oversteer_seen_lap) >= IMPROVE_LAP_GAP
        {
            if self.praise("Jack", "oversteer_improved") {
                self.oversteer_improve_acknowledged = true;
            }
            return; // One positive feedback per lap to avoid flooding
        }

        // Jack: understeer improved
        if self.last_understeer_warning_lap > 0
            && !self.understeer_improve_acknowledged
            && lap_number - self.last_understeer_warning_lap.max(self.last_understeer_seen_lap) >= IMPROVE_LAP_GAP
        {
            if self.praise("Jack", "understeer_improved") {
                self.understeer_improve_acknowledged = true;
            }
            return;
        }

        // Jack: lockup improved
        if self.last_lockup_warning_lap > 0
            && !self.lockup_improve_acknowledged
            && lap_number - self.last_lockup_warning_lap.max(self.last_lockup_seen_lap) >= IMPROVE_LAP_GAP
        {
            if self.praise("Jack", "lockup_improved") {
                self.lockup_improve_acknowledged = true;
            }
            return;
        }

        // Jack: coasting improved
        if self.coasting_warned && !self.coasting_improve_acknowledged && self.coasting_clean_laps >= IMPROVE_LAP_GAP {
            if self.praise("Jack", "coasting_improved") {
                self.coasting_improve_acknowledged = true;
            }
            return;
        }

        // Carlo: brake temps improved
        if self.last_brake_temp_warning_lap > 0
            && !self.brake_temp_improve_acknowledged
            && lap_number - self.last_brake_temp_warning_lap >= IMPROVE_LAP_GAP
            && !self.brake_temp_critical_warned
        {
            if self.praise("Carlo", "brake_temp_improved") {
                self.brake_temp_improve_acknowledged = true;
            }
            return;
        }

        // Jack: lap times trending down (improving)
        let technique = matches!(
            self.session_type,
            SessionState::Practice | SessionState::Test | SessionState::Qualify | SessionState::TimeAttack
        );
        if self.recent_lap_times.len() >= 3
            && technique
            && lap_number != self.pb_praised_lap
            && !self.race_tactics.as_ref().is_some_and(|t| t.best_lap_just_said())
        {
            let times: Vec<f32> = self.recent_lap_times.iter().copied().collect();
            let n = times.len();
            // Check if the last 3 laps show a downward trend, within 2% of the best
            let improving = times[n - 1] < times[n - 2] && times[n - 2] < times[n - 3] && times[n - 1] < best_lap_time * 1.02;
            let now = self.coach_now();
            if improving && now - self.trend_praised_at >= TREND_PRAISE_SECONDS {
                let msg = self.response("Jack", "lap_time_improving");
                if !msg.is_empty() && self.can_speak("lap_time_improving") && self.speak(&msg, "Jack", "lap_time_improving") {
                    self.trend_praised_at = now;
                }
            }
        }
    }

    /// Main analysis method: call every telemetry update.
    pub fn analyze_telemetry(&mut self, t: &TelemetryData) {
        self.pump();
        let frame = Rc::new(t.clone());
        self.sync();
        self.analyze(&frame);
        self.sync();
        self.pump();
    }

    fn analyze(&mut self, frame: &Rc<TelemetryData>) {
        let t: &TelemetryData = frame;
        self.note_talk_back_tick(frame);

        // Carlo in the menu and the garage too: there you set the setup.
        if self.carlo_enabled() {
            self.update_race_engineer(t);
        }
        // The gear ratios as driven and where the driver shifts, for the HUD's shift light and Carlo
        self.update_shift_points(t);

        // Fred always watches, on the formation lap too.
        if !self.drift_mode {
            self.sync();
            self.commentary.borrow_mut().observe(t);
        }
        self.check_race_finished(t);

        // The formation lap does not count as "racing", but Jack has something to say there.
        if t.session_state == SessionState::FormationLap && t.game_state == GameState::IngamePlaying && !self.drift_mode {
            self.update_corner_coach(t);
        }

        // In drift mode going sideways is the point: the driving warnings below would call every drift a mistake.
        if !t.is_racing() || self.drift_mode {
            self.hide_brake_trainer();
            if t.session_state != SessionState::FormationLap {
                if let Some(coach) = self.corner_coach.as_mut() {
                    coach.pause();
                }
                self.after_corner_coach();
            }
            return;
        }

        // Jack as corner coach: every frame, apart from the priority chain below (the count-down must come on the
        // beat, not only when nobody else talks).
        self.update_corner_coach(t);
        self.update_brake_trainer(t);
        self.calm_tick(t); // Jack's AI line, only in a calm moment

        // Flags, race control and your own offs: at once, apart from the priority chain (RaceAwareness).
        self.update_awareness(t);
        self.update_car_health(t);
        self.update_session_watches(t);
        self.update_traffic_praise(t);
        self.adopt_game_windows(t);
        self.track_axle_heat(t);
        self.update_ffb_clipping(t);
        self.update_practice(t);
        self.update_memory();

        self.latest_telemetry = Some(frame.clone());

        // Track fuel per lap
        self.track_fuel_consumption(t);
        self.fuel_model.update_in_pit_lane(t.fuel_liters(), t.laps_completed, t.last_lap_time, t.pit_mode != PitMode::None);

        // Collect stint data for Carlo's pit-side setup analysis (only while on track, not in pits)
        if t.pit_mode == PitMode::None && t.speed_kph() > 30.0 {
            self.collect_stint_data(t);
        }

        // Pit stop: Carlo's analysis and a clean slate, whoever talks.
        self.track_pit_stop(t);
        self.sync();

        // Priority order: Damage > Collision > FuelSituation > BrakeTemp > Commentary (Fred) > Tyres >
        //   OversteerUndersteer > Lockup (Jack) > LockupTyreWarning (Carlo) > Weather > Coasting
        if self.check_damage(t) {
            return;
        }
        if self.check_collision(t) {
            return;
        }
        if self.rally_mode {
            // On a stage: sideways is the point, there are no laps and no field.
            self.check_brake_temps(t);
            return;
        }
        if self.check_fuel_situation(t) {
            return;
        }
        if self.check_brake_temps(t) {
            return;
        }
        if self.commentary.borrow_mut().speak_next() {
            return;
        }
        if self.check_tyres(t) {
            return;
        }
        if self.session_type == SessionState::Race && self.check_tyre_wear(t) {
            return;
        }
        if self.check_oversteer_understeer(t) {
            return;
        }
        if self.check_lockup(t) {
            return;
        }
        if self.check_lockup_tyre_warning(t) {
            return;
        }
        if self.check_weather_change(t) {
            return;
        }
        if self.check_coasting(t) {
            return;
        }

        // Session phase-aware: qualify hot lap detection, at the beginning of a potential hot lap
        if self.session_type == SessionState::Qualify
            && t.current_lap >= 2
            && t.lap_distance > 0.1 * t.track_length
            && t.lap_distance < 0.3 * t.track_length
            && self.can_speak("qualify_hot_lap")
            && self.lap_count >= 2
        {
            let msg = self.response("Jack", "qualify_hot_lap");
            if !msg.is_empty() {
                self.speak(&msg, "Jack", "qualify_hot_lap");
            }
        }
    }

    /// Collect telemetry data during the stint for Carlo's pit-side analysis. Called every tick while driving on
    /// track.
    fn collect_stint_data(&mut self, t: &TelemetryData) {
        self.stint_sample_count += 1;
        for i in 0..4 {
            // Accumulate tyre temps (overall and across-tread profile) and brake temps
            self.stint_tyre_temp_sum[i] += t.tyre_temp[i];
            self.stint_tyre_temp_left_sum[i] += t.tyre_temp_left[i];
            self.stint_tyre_temp_center_sum[i] += t.tyre_temp_center[i];
            self.stint_tyre_temp_right_sum[i] += t.tyre_temp_right[i];
        }
        for i in 0..4 {
            self.stint_brake_temp_sum[i] += t.brake_temp[i];
        }
        // Track minimum ride heights
        for i in 0..4 {
            if t.ride_height[i] > 0.0 && t.ride_height[i] < self.stint_ride_height_min[i] {
                self.stint_ride_height_min[i] = t.ride_height[i];
            }
        }
    }

    /// Over- and understeer (see `BalanceDetector`): a slide caught with countersteer, or a car that will not turn,
    /// and neutral steer left alone. Jack only says something when it happens in the same corner on two of the last
    /// three laps (once is a moment, twice is a pattern) and he names the corner.
    fn check_oversteer_understeer(&mut self, t: &TelemetryData) -> bool {
        let now = self.wall_now();
        let dt = if self.last_balance_sample == f64::NEG_INFINITY { 0.0 } else { (now - self.last_balance_sample) as f32 };
        self.last_balance_sample = now;

        let Some(ev) = self.balance.update(
            dt,
            t.speed,
            t.steering,
            t.angular_velocity[1],
            t.local_velocity[0],
            t.local_velocity[2],
            t.throttle,
            t.brake,
            t.lap_distance,
        ) else {
            return false;
        };

        let over = ev.kind == BalanceKind::Oversteer;
        let exit = ev.phase == BalancePhase::Exit;

        let corner = self.corner_name_at(t.lap_distance);
        let spot = corner.clone().unwrap_or_else(|| format!("@{}", (t.lap_distance / 150.0) as i32));
        let key = format!("{:?}|{:?}|{spot}", ev.kind, ev.phase);
        let lap = t.laps_completed;
        let laps = self.balance_laps.entry(key.clone()).or_default();
        if !laps.contains(&lap) {
            laps.push(lap);
        }
        laps.retain(|l| lap - l <= 2);
        let count = laps.len();
        // Still there after Jack's warning (a pattern again, or at the spot he named): not yet "the oversteer is gone"
        if count >= 2 || self.balance_said_lap.contains_key(&key) {
            if over {
                self.last_oversteer_seen_lap = self.lap_count;
            } else {
                self.last_understeer_seen_lap = self.lap_count;
            }
        }
        if count < 2 {
            return false;
        }
        if self.balance_said_lap.get(&key).is_some_and(|said| lap - said < 5) {
            return false;
        }
        // no lessons in a race (CoachingEngine.SessionPolicy)
        if self.corner_coach_teaching() || self.racing_now() {
            return false;
        }

        let category = match (over, exit) {
            (true, true) => "oversteer_exit_jack",
            (true, false) => "oversteer_entry_jack",
            (false, true) => "understeer_exit_jack",
            (false, false) => "understeer_entry_jack",
        };
        let tip = self.response("Jack", category);
        if tip.is_empty() || !self.can_speak(category) {
            return false;
        }
        let place = corner.as_ref().and_then(|corner| safe_format(&self.response("Jack", "balance_where"), &[corner.as_str().into()]));
        let message = match place {
            Some(place) if !place.is_empty() => format!("{place} {tip}"),
            _ => tip,
        };
        if !self.speak(&message, "Jack", category) {
            return false;
        }

        self.balance_said_lap.insert(key, lap);
        if over {
            self.trigger_gemini_live("oversteer_detected", t.lap_distance);
            self.last_oversteer_warning_lap = self.lap_count;
            self.oversteer_improve_acknowledged = false;
        } else {
            self.trigger_gemini_live("understeer_detected", t.lap_distance);
            self.last_understeer_warning_lap = self.lap_count;
            self.understeer_improve_acknowledged = false;
        }
        true
    }

    /// What must happen at a pit stop of the player, whether or not Fred says something about it: Carlo's analysis
    /// when the car is in its box, and after leaving a clean slate (fresh tyres, a new stint).
    fn track_pit_stop(&mut self, t: &TelemetryData) {
        if t.pit_mode == PitMode::InPit && !self.in_pit_stop {
            self.in_pit_stop = true;
            // With the race engineer Carlo does that himself.
            if self.engineer.is_none() {
                self.defer(10.0, Deferred::PitSetupAdvice);
            }
        } else if t.pit_mode == PitMode::None && self.in_pit_stop {
            self.in_pit_stop = false;

            self.car_health.repaired(t);

            // Reset tyre warnings after pit (fresh tyres)
            self.tyres_cold_warned = false;
            self.tyres_hot_warned = false;
            self.oversteer_warned = false;
            self.understeer_warned = false;

            // Reset stint data for the new stint
            self.reset_stint_data();
        }
    }

    /// Carlo's engineer talk during the race: how the tyres are, and whether the fuel lasts. Not a warning but a
    /// state of affairs. Tyres and fuel in turn, with a few laps in between.
    fn give_race_status(&mut self, t: &TelemetryData, lap_number: i32) {
        if lap_number - self.last_race_status_lap < RACE_STATUS_LAP_INTERVAL {
            return;
        }
        if lap_number < 2 {
            return; // the first lap says nothing yet
        }

        self.race_status_tyres_next = !self.race_status_tyres_next;
        // The race engineer does the fuel (with the plan and the stops); then only the tyres remain here.
        if self.race_status_tyres_next || self.engineer.is_some() {
            if self.report_tyre_status(t) {
                self.last_race_status_lap = lap_number;
            }
        } else if self.report_fuel_status(t) {
            self.last_race_status_lap = lap_number;
        }
    }

    /// The worst tyre and how far it is; calm when there is margin, warning when it runs towards the cliff.
    fn report_tyre_status(&mut self, t: &TelemetryData) -> bool {
        let (worst, worst_tyre) = worst_tyre(t);

        // Hardly anything worn yet: not said, that is no news.
        if worst < 8.0 {
            return false;
        }

        let trigger = if worst > TYRE_WEAR_WARNING { "race_tyre_worn" } else { "race_tyre_status" };
        if !self.can_speak(trigger) {
            return false;
        }
        let template = self.response("Carlo", trigger);
        if template.is_empty() {
            return false;
        }
        let Some(message) = safe_format(&template, &[worst_tyre.into(), worst.into()]) else {
            return false;
        };
        self.speak(&message, "Carlo", trigger);
        true
    }

    /// The fuel strategy: how much the car uses per lap, how long the tank lasts, and whether that reaches the end.
    /// Everything from the `FuelModel`, which counts in litres.
    fn report_fuel_status(&mut self, t: &TelemetryData) -> bool {
        if !self.fuel_model.has_estimate() {
            return false;
        }
        let litres_now = t.fuel_liters();
        let litres_per_lap = self.fuel_model.litres_per_lap();
        let lasts_laps = self.fuel_model.laps_till_empty(litres_now);
        if !(0.0..=60.0).contains(&lasts_laps) {
            return false; // no real race
        }

        let to_go = self.get_session_remaining_laps(t);

        // Reaches it easily: a reassuring word with the key numbers. Getting tight: a warning.
        let tight = to_go >= 0.0 && (lasts_laps - to_go) < 1.5;
        let trigger = if tight { "race_fuel_tight" } else { "race_fuel_strategy" };
        if !self.can_speak(trigger) {
            return false;
        }
        let template = self.response("Carlo", trigger);
        if template.is_empty() {
            return false;
        }

        let message = if tight {
            safe_format(&template, &[])
        } else {
            // litres per lap, laps until empty, and the time until empty when we know it.
            let sec = self.fuel_model.seconds_till_empty(litres_now);
            let time = if sec > 0.0 {
                L::get_args("speech.time_left", &[((sec / 60.0) as i32).into(), ((sec % 60.0) as i32).into()])
            } else {
                L::get("speech.plenty_of_time")
            };
            safe_format(&template, &[litres_per_lap.into(), lasts_laps.into(), time.into()])
        };
        let Some(message) = message else {
            return false;
        };
        self.speak(&message, "Carlo", trigger);
        true
    }

    /// `GeneratePitSetupAdvice` (in the pits) and `GenerateStintSetupAdvice` (under way): pit-side setup advice based
    /// on stint telemetry. Analyses tyre pressure (centre against edge temperatures), aero balance (front against
    /// rear temperatures), ride height (bottoming) and brake bias (front against rear brake temperatures).
    fn generate_setup_advice(&mut self, in_pits: bool) {
        if !self.carlo_enabled() {
            return;
        }
        if if in_pits { self.pit_setup_advice_given } else { self.stint_setup_advice_given } {
            return;
        }
        if self.stint_sample_count < 200 {
            return; // Need at least ~10 seconds of driving data
        }
        if in_pits {
            self.pit_setup_advice_given = true;
        } else {
            self.stint_setup_advice_given = true;
        }

        let mut recommendations: Vec<(String, String)> = Vec::new();

        // Averages from the stint
        let n = self.stint_sample_count as f32;
        let avg = |sum: &[f32; 4]| [sum[0] / n, sum[1] / n, sum[2] / n, sum[3] / n];
        let avg_tyre_temp = avg(&self.stint_tyre_temp_sum);
        let avg_left = avg(&self.stint_tyre_temp_left_sum);
        let avg_center = avg(&self.stint_tyre_temp_center_sum);
        let avg_right = avg(&self.stint_tyre_temp_right_sum);
        let avg_brake_temp = avg(&self.stint_brake_temp_sum);

        // 1. Tyre pressure (centre against edge temperatures)
        self.analyse_axle_pressure(&L::get("speech.axle_front"), &avg_left, &avg_center, &avg_right, 0, 1, &mut recommendations);
        self.analyse_axle_pressure(&L::get("speech.axle_rear"), &avg_left, &avg_center, &avg_right, 2, 3, &mut recommendations);

        // 2. Aero balance (front against rear tyre temperatures)
        let front_temp_avg = (avg_tyre_temp[0] + avg_tyre_temp[1]) / 2.0;
        let rear_temp_avg = (avg_tyre_temp[2] + avg_tyre_temp[3]) / 2.0;
        let balance_delta = rear_temp_avg - front_temp_avg;
        let wings: [FmtArg; 2] = [self.setup_wing_front.into(), self.setup_wing_rear.into()];
        if balance_delta > 8.0 || self.oversteer_warned {
            let msg = self.response("Carlo", "pit_setup_more_rear_wing");
            if !msg.is_empty() {
                recommendations.push(("pit_setup_more_rear_wing".to_string(), format_or_template(&msg, &wings)));
            }
        } else if balance_delta < -8.0 || self.understeer_warned {
            let msg = self.response("Carlo", "pit_setup_more_front_wing");
            if !msg.is_empty() {
                recommendations.push(("pit_setup_more_front_wing".to_string(), format_or_template(&msg, &wings)));
            }
        }

        // 3. Ride height (bottoming detection: under 15 mm)
        let min = self.stint_ride_height_min;
        if min.iter().any(|&h| h < f32::MAX && h < 0.015) {
            let known = |h: f32| if h < f32::MAX { h } else { 1.0 };
            let front_min = known(min[0]).min(known(min[1])) * 1000.0; // to mm
            let rear_min = known(min[2]).min(known(min[3])) * 1000.0;
            let msg = self.response("Carlo", "pit_setup_ride_height");
            if !msg.is_empty() {
                recommendations
                    .push(("pit_setup_ride_height".to_string(), format_or_template(&msg, &[front_min.into(), rear_min.into()])));
            }
        }

        // 4. Brake bias (front against rear brake temperatures)
        let avg_front_brake = (avg_brake_temp[0] + avg_brake_temp[1]) / 2.0;
        let avg_rear_brake = (avg_brake_temp[2] + avg_brake_temp[3]) / 2.0;
        let bias: [FmtArg; 1] = [(self.setup_brake_bias * 100.0).into()];
        if avg_rear_brake > avg_front_brake + 30.0 && avg_front_brake > 0.0 {
            let msg = self.response("Carlo", "pit_setup_brake_bias_forward");
            if !msg.is_empty() {
                recommendations.push(("pit_setup_brake_bias_forward".to_string(), format_or_template(&msg, &bias)));
            }
        } else if avg_front_brake > avg_rear_brake + 30.0 && avg_rear_brake > 0.0 {
            let msg = self.response("Carlo", "pit_setup_brake_bias_rearward");
            if !msg.is_empty() {
                recommendations.push(("pit_setup_brake_bias_rearward".to_string(), format_or_template(&msg, &bias)));
            }
        }

        // Deliver the advice
        if recommendations.is_empty() {
            // No issues found: positive feedback
            let msg = self.response("Carlo", "pit_setup_all_good");
            if !msg.is_empty() {
                self.speak(&msg, "Carlo", "pit_setup_all_good");
            }
            return;
        }

        // Opening message: in the pits it is about changes, under way about what the car does right now.
        let opening_trigger = if in_pits { "pit_setup_opening" } else { "stint_setup_opening" };
        let opening = self.response("Carlo", opening_trigger);
        if !opening.is_empty() {
            self.speak(&opening, "Carlo", opening_trigger);
        }

        // Queue the recommendations with delays between them (max 3): 10 s, 20 s, 30 s after the opening
        let count = recommendations.len().min(3);
        for (i, (trigger, message)) in recommendations.iter().take(count).enumerate() {
            self.defer((i + 1) as f64 * 10.0, Deferred::Say { message: message.clone(), voice: "Carlo", trigger: trigger.clone() });
        }

        // For the dashboard
        recommendations.truncate(count);
        self.core().emit(EngineEvent::PitSetupAdvice(recommendations));
    }

    /// Tyre pressure for one axle from the centre against edge temperature profile. Centre hotter than the edges:
    /// overinflated. Edges hotter than the centre: underinflated.
    #[allow(clippy::too_many_arguments)]
    fn analyse_axle_pressure(
        &self,
        axle_name: &str,
        avg_left: &[f32; 4],
        avg_center: &[f32; 4],
        avg_right: &[f32; 4],
        idx1: usize,
        idx2: usize,
        recommendations: &mut Vec<(String, String)>,
    ) {
        let center_avg = (avg_center[idx1] + avg_center[idx2]) / 2.0;
        let edge_avg = ((avg_left[idx1] + avg_right[idx1]) / 2.0 + (avg_left[idx2] + avg_right[idx2]) / 2.0) / 2.0;
        if center_avg < 10.0 || edge_avg < 10.0 {
            return; // No valid data
        }
        let pressure_delta = center_avg - edge_avg;
        if pressure_delta > 5.0 {
            let msg = self.response("Carlo", "pit_setup_pressure_high");
            if !msg.is_empty() {
                recommendations
                    .push(("pit_setup_pressure_high".to_string(), format_or_template(&msg, &[axle_name.into(), pressure_delta.into()])));
            }
        } else if pressure_delta < -5.0 {
            let msg = self.response("Carlo", "pit_setup_pressure_low");
            if !msg.is_empty() {
                recommendations.push((
                    "pit_setup_pressure_low".to_string(),
                    format_or_template(&msg, &[axle_name.into(), pressure_delta.abs().into()]),
                ));
            }
        }
    }

    /// Collision detection, split into major and minor.
    fn check_collision(&mut self, t: &TelemetryData) -> bool {
        if t.last_collision_magnitude <= 0.0 {
            return false;
        }
        if t.last_collision_magnitude == self.last_collision_magnitude {
            return false;
        }
        let now = self.wall_now();
        if now - self.last_collision_time < 10.0 {
            return false;
        }

        self.last_collision_magnitude = t.last_collision_magnitude;
        self.last_collision_time = now;

        // LastCollisionIndex == -1 means wall or barrier, >= 0 means an opponent's car
        let is_wall_contact = t.last_collision_index < 0;
        let is_major = t.last_collision_magnitude > 50.0;
        let is_minor = t.last_collision_magnitude > 5.0;
        if !is_minor {
            return false;
        }

        // Fred reports it (with whom, and where), Carlo looks at the damage after a big hit.
        let spoke = self.commentary.borrow_mut().player_contact(t, is_wall_contact, is_major);
        if is_major {
            self.speak_damage_check(damage_total(t));
        }
        spoke
    }

    /// Carlo asks how the car feels, 3 s after a big hit, but only when the game shows damage that was not there
    /// before it.
    fn speak_damage_check(&mut self, damage_before: f32) {
        if !self.carlo_enabled() {
            return;
        }
        self.defer(3.0, Deferred::DamageCheck { damage_before });
    }

    fn track_fuel_consumption(&mut self, t: &TelemetryData) {
        // Track fuel used per lap
        if t.laps_completed > self.last_laps_completed && self.last_lap_fuel_level > 0.0 {
            let fuel_used_this_lap = self.last_lap_fuel_level - t.fuel_level;
            if fuel_used_this_lap > 0.0 && fuel_used_this_lap < 0.5 {
                self.total_fuel_used_per_lap += fuel_used_this_lap;
                self.fuel_lap_sample_count += 1;
                self.fuel_per_lap = self.total_fuel_used_per_lap / self.fuel_lap_sample_count as f32;
            }
            self.last_lap_fuel_level = t.fuel_level;
        }
    }

    /// Smart fuel situation check. Only warns when fuel is insufficient to finish the session. Calculates exact
    /// litres needed and the pit window.
    fn check_fuel_situation(&mut self, t: &TelemetryData) -> bool {
        if !self.carlo_enabled() {
            return false;
        }
        // The race engineer calls the stops, with litres and tyres.
        if self.engineer.is_some() {
            return false;
        }
        // Need at least 2 laps of consumption data before making predictions
        if self.fuel_per_lap <= 0.0 || self.fuel_lap_sample_count < 2 {
            return false;
        }

        let fuel_remaining_laps = t.fuel_level / self.fuel_per_lap;
        let session_remaining_laps = self.get_session_remaining_laps(t);

        // Can't determine session length: don't speculate
        if session_remaining_laps < 0.0 {
            return false;
        }
        // Sufficient: fuel lasts until the end, silence
        if fuel_remaining_laps >= session_remaining_laps {
            return false;
        }

        // Critical: less than 2 laps of fuel and the session has more to go
        if fuel_remaining_laps < 2.0 && session_remaining_laps > 1.0 && !self.fuel_critical_warned {
            let msg = self.response("Carlo", "fuel_critical_smart");
            if !msg.is_empty() && self.can_speak("fuel_critical_smart") {
                self.speak(&format_or_template(&msg, &[fuel_remaining_laps.into()]), "Carlo", "fuel_critical_smart");
                self.fuel_critical_warned = true;
                return true;
            }
        }

        // Pit needed: fuel won't last to the end, but not critical yet
        if !self.fuel_pit_needed_warned && fuel_remaining_laps > 2.0 {
            let deficit_laps = session_remaining_laps - fuel_remaining_laps;
            let fuel_per_lap_litres = self.fuel_per_lap * t.fuel_capacity;
            let litres_needed = (deficit_laps + 2.0) * fuel_per_lap_litres; // +2 lap safety margin
            let pit_in_laps = (fuel_remaining_laps - 3.0).max(1.0); // Pit 3 laps before running out

            let msg = self.response("Carlo", "fuel_pit_needed");
            if !msg.is_empty() && self.can_speak("fuel_pit_needed") {
                let line = format_or_template(
                    &msg,
                    &[
                        f64::from(litres_needed).ceil().into(), // {0} litres needed
                        pit_in_laps.into(),                     // {1} pit in X laps
                        fuel_remaining_laps.into(),             // {2} fuel laps remaining
                        session_remaining_laps.into(),          // {3} session laps remaining
                    ],
                );
                self.speak(&line, "Carlo", "fuel_pit_needed");
                self.fuel_pit_needed_warned = true;
                return true;
            }
        }
        false
    }

    /// Weather change detection (Carlo).
    fn check_weather_change(&mut self, t: &TelemetryData) -> bool {
        // In the race the race engineer calls the rain, with the stop.
        if self.engineer.is_some() && matches!(self.session_type, SessionState::Race | SessionState::FormationLap) {
            self.rain_density = t.rain_density;
            return false;
        }

        // Rain starting
        if t.rain_density > 0.1 && self.rain_density < 0.05 && !self.rain_start_warned {
            self.rain_start_warned = true;
            self.rain_stop_warned = false;
            if self.can_speak("weather_rain_start") {
                let msg = self.response("Carlo", "weather_rain_start");
                if !msg.is_empty() {
                    self.speak(&msg, "Carlo", "weather_rain_start");
                    self.rain_density = t.rain_density;
                    return true;
                }
            }
        }

        // Rain stopping
        if t.rain_density < 0.05 && self.rain_density > 0.1 && !self.rain_stop_warned {
            self.rain_stop_warned = true;
            self.rain_start_warned = false;
            if self.can_speak("weather_rain_stop") {
                let msg = self.response("Carlo", "weather_rain_stop");
                if !msg.is_empty() {
                    self.speak(&msg, "Carlo", "weather_rain_stop");
                    self.rain_density = t.rain_density;
                    return true;
                }
            }
        }

        self.rain_density = t.rain_density;
        false
    }

    /// Brake temperature monitoring (Carlo).
    fn check_brake_temps(&mut self, t: &TelemetryData) -> bool {
        if !self.carlo_enabled() {
            return false;
        }

        // Per-axle monitoring: front and rear brakes analysed separately
        let front_avg = (t.brake_temp[0] + t.brake_temp[1]) / 2.0;
        let rear_avg = (t.brake_temp[2] + t.brake_temp[3]) / 2.0;

        // Sustained temperature: an exponential moving average smooths out brief spikes. Only warn when the
        // temperature stays high for multiple seconds.
        const ALPHA: f32 = 0.1;
        self.sustained_brake_temp_front = if self.sustained_brake_temp_front < 1.0 {
            front_avg // initialise on the first call
        } else {
            self.sustained_brake_temp_front * (1.0 - ALPHA) + front_avg * ALPHA
        };
        self.sustained_brake_temp_rear = if self.sustained_brake_temp_rear < 1.0 {
            rear_avg
        } else {
            self.sustained_brake_temp_rear * (1.0 - ALPHA) + rear_avg * ALPHA
        };
        let sustained_hottest = self.sustained_brake_temp_front.max(self.sustained_brake_temp_rear);

        // Count how long we have been above the car's limit (carbon or steel: BrakeWindow)
        let window = self.brake_window;
        if sustained_hottest > window.hot {
            self.brake_above_critical_ticks += 1;
        } else {
            self.brake_above_critical_ticks = 0;
        }

        // Only proceed with warnings after sustained high temperatures and the cooldown
        let now = self.wall_now();
        if now - self.last_brake_temp_warning < 60.0 {
            return false;
        }

        // Danger zone: warping or failure risk
        if sustained_hottest > window.danger && self.brake_above_critical_ticks > BRAKE_TEMP_SUSTAINED_TICKS && self.brake_temp_critical_warned {
            let msg = self.response("Carlo", "brake_temp_danger");
            if !msg.is_empty() && self.can_speak("brake_temp_danger") {
                self.speak(&format_or_template(&msg, &[(sustained_hottest as i32).into()]), "Carlo", "brake_temp_danger");
                self.last_brake_temp_warning = now;
                return true;
            }
        }
        // Critical: severe fade
        else if sustained_hottest > window.hot && self.brake_above_critical_ticks > BRAKE_TEMP_SUSTAINED_TICKS && !self.brake_temp_critical_warned {
            let msg = self.response("Carlo", "brake_temp_critical");
            if !msg.is_empty() && self.can_speak("brake_temp_critical") {
                // What to change, not only how to drive: open the ducts (at the next stop in practice and
                // qualifying, for the next session in a race). Only for a car that has them, and in the same line.
                let mut warning = format_or_template(&msg, &[(sustained_hottest as i32).into()]);
                if self.engineer.as_ref().and_then(|e| e.car()).is_some_and(|car| car.has(SetupParam::BrakeDucts)) {
                    let when = if self.session_type == SessionState::Race { "brake_ducts_next_session" } else { "brake_ducts_next_stop" };
                    let ducts = self.response("Carlo", when);
                    if !ducts.is_empty() {
                        warning.push(' ');
                        warning.push_str(&ducts);
                    }
                }
                self.speak(&warning, "Carlo", "brake_temp_critical");
                self.last_brake_temp_warning = now;
                self.brake_temp_critical_warned = true;
                self.last_brake_temp_warning_lap = self.lap_count;
                self.brake_temp_improve_acknowledged = false;
                return true;
            }
        }

        // Brake bias: sustained front-rear differential. Not on a rally stage: the handbrake and left-foot braking
        // heat the rears, and a rally car runs more rear bias than a circuit car.
        if !self.rally_mode && self.sustained_brake_temp_rear > self.sustained_brake_temp_front + 50.0 && self.can_speak("brake_bias_rear") {
            let msg = self.response("Carlo", "brake_bias_rear");
            if !msg.is_empty() {
                self.speak(&msg, "Carlo", "brake_bias_rear");
                self.last_brake_temp_warning = now;
                return true;
            }
        }

        // Reset the critical warning when the sustained temperatures drop below optimal
        if sustained_hottest < window.recovered() {
            self.brake_temp_critical_warned = false;
        }
        false
    }

    /// Tyre wear monitoring (Carlo).
    fn check_tyre_wear(&mut self, t: &TelemetryData) -> bool {
        if !self.carlo_enabled() {
            return false;
        }

        // Track tyre wear at the start
        if self.tyre_wear_samples == 0 {
            self.tyre_wear_last_lap = t.tyre_wear;
        }

        // Update wear per lap on lap completion
        if t.laps_completed > self.last_laps_completed && self.tyre_wear_samples > 0 {
            for i in 0..4 {
                let wear_this_lap = t.tyre_wear[i] - self.tyre_wear_last_lap[i];
                if wear_this_lap > 0.0 {
                    self.tyre_wear_per_lap[i] = (self.tyre_wear_per_lap[i] * self.tyre_wear_samples as f32 + wear_this_lap)
                        / (self.tyre_wear_samples + 1) as f32;
                }
            }
            self.tyre_wear_samples += 1;
            self.tyre_wear_last_lap = t.tyre_wear;
        }

        // Progressive wear warnings with degradation cliff awareness
        let (max_wear_pct, worst) = worst_tyre(t);

        // Tiered warnings: cliff approaching, at the cliff, dangerous
        if max_wear_pct > TYRE_WEAR_DANGEROUS && !self.tyre_wear_warned {
            let msg = self.response("Carlo", "tyre_wear_dangerous");
            if !msg.is_empty() && self.can_speak("tyre_wear_dangerous") {
                self.speak(&format_or_template(&msg, &[worst.into(), max_wear_pct.into()]), "Carlo", "tyre_wear_dangerous");
                self.tyre_wear_warned = true;
                return true;
            }
        } else if max_wear_pct > TYRE_WEAR_CRITICAL && !self.tyre_cliff_warned {
            let msg = self.response("Carlo", "tyre_wear_cliff");
            if !msg.is_empty() && self.can_speak("tyre_wear_cliff") {
                self.speak(&format_or_template(&msg, &[worst.into(), max_wear_pct.into()]), "Carlo", "tyre_wear_cliff");
                self.tyre_cliff_warned = true;
                return true;
            }
        } else if max_wear_pct > TYRE_WEAR_WARNING && !self.tyre_cliff_warned {
            let msg = self.response("Carlo", "tyre_wear_warning");
            if !msg.is_empty() && self.can_speak("tyre_wear_warning") {
                self.speak(&format_or_template(&msg, &[worst.into(), max_wear_pct.into()]), "Carlo", "tyre_wear_warning");
                return true;
            }
        }

        // Check for uneven wear (left against right)
        if !self.tyre_wear_uneven_warned && self.tyre_wear_samples >= 3 {
            let front_delta = (t.tyre_wear[0] * 100.0 - t.tyre_wear[1] * 100.0).abs();
            let rear_delta = (t.tyre_wear[2] * 100.0 - t.tyre_wear[3] * 100.0).abs();
            let max_delta = front_delta.max(rear_delta);
            if max_delta > TYRE_WEAR_UNEVEN_THRESHOLD {
                let msg = self.response("Carlo", "tyre_wear_uneven");
                if !msg.is_empty() && self.can_speak("tyre_wear_uneven") {
                    self.speak(&format_or_template(&msg, &[max_delta.into()]), "Carlo", "tyre_wear_uneven");
                    self.tyre_wear_uneven_warned = true;
                    return true;
                }
            }
        }
        false
    }

    /// Coasting gap detection (Jack).
    fn check_coasting(&mut self, t: &TelemetryData) -> bool {
        if !self.jack_enabled() {
            return false;
        }
        // Jack works corner by corner: no tip that names no corner. And no lessons in a race (SessionPolicy).
        if self.corner_coach_teaching() || self.racing_now() {
            return false;
        }
        if t.speed_kph() < 30.0 {
            return false; // Ignore at low speed
        }
        self.coasting_measured_this_lap = true;

        let currently_coasting = t.brake < 0.05 && t.throttle < 0.05 && t.steering.abs() > 0.10;
        if currently_coasting && !self.is_coasting {
            self.is_coasting = true;
            self.coasting_start_time = t.current_lap_time;
        } else if !currently_coasting && self.is_coasting {
            let coast_duration = t.current_lap_time - self.coasting_start_time;
            self.is_coasting = false;
            if coast_duration > COASTING_MODERATE {
                self.coasting_this_lap += 1;
            }
        }
        // Said once a session, when it is a habit; after that only measured, for "the coasting is gone"
        if self.coasting_warned || !self.coasting_due {
            return false;
        }

        let trigger = if self.coasting_severe { "coasting_severe" } else { "coasting_detected" };
        let msg = self.response("Jack", trigger);
        if !msg.is_empty() && self.can_speak(trigger) {
            self.speak(&msg, "Jack", trigger);
            self.coasting_warned = true;
            self.coasting_due = false;
            self.coasting_improve_acknowledged = false;
            self.coasting_clean_laps = 0;
            self.coasting_skip_lap = true;
            return true;
        }
        false
    }

    /// A lap done. Before the warning: is coasting a habit (two of the last three laps with
    /// [`COASTING_LAP_MOMENTS`] or more)? After it: was this a lap with at most one moment of coasting? The first lap
    /// of a session and a lap with an off do not count.
    fn coasting_lap_done(&mut self, lap_number: i32) {
        let counted = self.coasting_measured_this_lap && self.coasting_first_lap_done && !self.off_track_laps.contains(&(lap_number - 1));
        self.coasting_first_lap_done = true;
        if counted && self.coasting_warned {
            if self.coasting_skip_lap {
                self.coasting_skip_lap = false; // the lap of the warning itself
            } else if self.coasting_this_lap <= 1 {
                self.coasting_clean_laps += 1;
            } else {
                self.coasting_clean_laps = 0;
            }
        } else if counted {
            self.coasting_recent_laps.push_back(self.coasting_this_lap);
            while self.coasting_recent_laps.len() > 3 {
                self.coasting_recent_laps.pop_front();
            }
            let heavy: Vec<i32> = self.coasting_recent_laps.iter().copied().filter(|&n| n >= COASTING_LAP_MOMENTS).collect();
            if heavy.len() >= 2 {
                self.coasting_due = true;
                self.coasting_severe = heavy.iter().all(|&n| n >= COASTING_SEVERE_MOMENTS);
            }
        }
        self.coasting_this_lap = 0;
        self.coasting_measured_this_lap = false;
    }

    fn check_tyres(&mut self, t: &TelemetryData) -> bool {
        if !self.carlo_enabled() {
            return false;
        }
        let now = self.wall_now();
        if now - self.last_tyre_warning < 60.0 {
            return false;
        }

        let max_temp = t.tyre_temp.iter().copied().fold(f32::MIN, f32::max);
        // The game gives no tyre temperatures (DiRT Rally 2.0): all 0 is not "cold".
        if max_temp <= 0.0 {
            return false;
        }

        // Critical overheating on any single tyre (blistering risk): always warn
        if max_temp > self.tyre_window.overheating && !self.tyres_hot_warned {
            let message = self.response("Carlo", "tyres_critical");
            if !message.is_empty() && self.can_speak("tyres_critical") {
                self.speak(&format_or_template(&message, &[max_temp.into()]), "Carlo", "tyres_critical");
                self.last_tyre_warning = now;
                self.tyres_hot_warned = true;
                return true;
            }
        }

        // Cold tyres: only in the first 3 laps (after that, the driver knows)
        let avg_temp = average(&t.tyre_temp);
        if self.lap_count <= 3 && avg_temp < self.tyre_window.cold && !self.tyres_cold_warned {
            let message = self.response("Carlo", "tyres_cold");
            if !message.is_empty() && self.can_speak("tyres_cold") {
                self.speak(&message, "Carlo", "tyres_cold");
                self.last_tyre_warning = now;
                self.tyres_cold_warned = true;
                return true;
            }
        }

        // Reset the hot warning when the temperatures drop below optimal
        if max_temp < self.tyre_window.recovered() {
            self.tyres_hot_warned = false;
        }

        // One axle hotter than the other and hot: the oversteer or understeer comes from there
        self.check_axle_heat()
    }

    fn check_lockup(&mut self, t: &TelemetryData) -> bool {
        if t.brake > 0.8 && t.abs_active && t.speed_kph() > 30.0 {
            self.consecutive_lockups += 1;
            if self.consecutive_lockups > 20 {
                self.last_lockup_seen_lap = self.lap_count;
            }

            // Not in a race, and not while Jack works corner by corner (the count goes on for the praise later)
            let now = self.wall_now();
            if self.consecutive_lockups > 20 && !self.racing_now() && !self.corner_coach_teaching() && now - self.last_lockup_warning > 30.0 {
                let message = self.response("Jack", "wheel_lockup");
                if !message.is_empty() && self.can_speak("wheel_lockup") {
                    self.speak(&message, "Jack", "wheel_lockup");
                    self.last_lockup_warning = now;
                    self.consecutive_lockups = 0;
                    self.last_lockup_warning_lap = self.lap_count;
                    self.lockup_improve_acknowledged = false;

                    // Flag for Carlo's follow-up tyre condition check
                    self.recent_lockup_detected = true;
                    self.last_lockup_detection = now;
                    return true;
                }
            }
        } else {
            self.consecutive_lockups = 0;
        }
        false
    }

    /// Carlo follows up on Jack's lockup warning with tyre condition info. Only when tyre wear is already notable
    /// (over 40%), warning about the flat-spotting risk. Waits 10+ seconds after the lockup to let Jack finish.
    fn check_lockup_tyre_warning(&mut self, t: &TelemetryData) -> bool {
        if !self.carlo_enabled() || !self.recent_lockup_detected || self.lockup_with_wear_warned {
            return false;
        }
        if self.wall_now() - self.last_lockup_detection < 10.0 {
            return false;
        }
        self.recent_lockup_detected = false; // Consume the flag

        let (max_wear_pct, worst) = worst_tyre(t);
        // Only warn if wear is already notable: lockups on fresh tyres are less of an issue
        if max_wear_pct > 40.0 {
            let msg = self.response("Carlo", "tyre_lockup_warning");
            if !msg.is_empty() && self.can_speak("tyre_lockup_warning") {
                self.speak(&format_or_template(&msg, &[worst.into(), max_wear_pct.into()]), "Carlo", "tyre_lockup_warning");
                self.lockup_with_wear_warned = true;
                return true;
            }
        }
        false
    }

    fn check_damage(&mut self, t: &TelemetryData) -> bool {
        if self.damage_warned {
            return false;
        }
        if self.car_health.damage_per_part {
            return false; // AMS2: Carlo names the part (CarHealth)
        }
        if t.aero_damage > 0.1 || t.engine_damage > 0.1 {
            let message = self.response("Carlo", "damage");
            if !message.is_empty() && self.can_speak("damage") {
                self.speak(&message, "Carlo", "damage");
                self.damage_warned = true;
                return true;
            }
        }
        false
    }

    /// Remaining laps in the session (lap-based or a time-based estimate). -1 if unknown.
    fn get_session_remaining_laps(&self, t: &TelemetryData) -> f32 {
        if self.laps_in_event > 0 && t.current_lap > 0 {
            // Lap-based session
            (self.laps_in_event - t.current_lap) as f32
        } else if t.session_time_remaining > 0.0 && !self.recent_lap_times.is_empty() {
            // Time-based session: estimate from the average lap time
            let times: Vec<f32> = self.recent_lap_times.iter().copied().collect();
            let avg_lap_time = average(&times);
            if avg_lap_time > 0.0 {
                t.session_time_remaining / avg_lap_time
            } else {
                -1.0
            }
        } else {
            -1.0
        }
    }

    /// Reset stint data for a new stint (called on pit exit and session start).
    fn reset_stint_data(&mut self) {
        self.stint_sample_count = 0;
        self.stint_tyre_temp_sum = [0.0; 4];
        self.stint_tyre_temp_left_sum = [0.0; 4];
        self.stint_tyre_temp_center_sum = [0.0; 4];
        self.stint_tyre_temp_right_sum = [0.0; 4];
        self.stint_brake_temp_sum = [0.0; 4];
        self.stint_ride_height_min = [f32::MAX; 4];
        self.pit_setup_advice_given = false;
    }

    /// Reset all state for a new session.
    fn reset_state(&mut self) {
        self.fuel_critical_warned = false;
        self.tyres_cold_warned = false;
        self.tyres_hot_warned = false;
        self.damage_warned = false;
        self.recent_lap_times.clear();
        self.best_lap_for_praise = 0.0;
        self.pb_praised_lap = -1;
        self.core().last_message_type = String::new();
        self.lap_count = 0;

        self.stint_setup_advice_given = false;
        self.last_race_status_lap = -99;
        self.race_status_tyres_next = false;
        self.fuel_model.reset();

        // Carlo: tyre wear
        self.tyre_wear_last_lap = [0.0; 4];
        self.tyre_wear_per_lap = [0.0; 4];
        self.tyre_wear_samples = 0;
        self.tyre_wear_warned = false;
        self.tyre_wear_uneven_warned = false;

        // Carlo: brake temperatures
        self.last_brake_temp_warning = f64::NEG_INFINITY;
        self.brake_temp_critical_warned = false;

        // Carlo
        self.oversteer_warned = false;
        self.understeer_warned = false;
        self.fuel_per_lap = 0.0;
        self.last_lap_fuel_level = 0.0;
        self.fuel_lap_sample_count = 0;
        self.total_fuel_used_per_lap = 0.0;
        self.fuel_pit_needed_warned = false;

        // Carlo: lockup tyre
        self.recent_lockup_detected = false;
        self.last_lockup_detection = f64::NEG_INFINITY;
        self.lockup_with_wear_warned = false;

        // Carlo: stint data for pit-side advice
        self.reset_stint_data();

        // The field (Fred starts again in RaceCommentary.StartSession)
        if let Some(tracker) = &self.participant_tracker {
            tracker.reset();
        }

        // Pit stop
        self.in_pit_stop = false;

        // Weather
        self.rain_start_warned = false;
        self.rain_stop_warned = false;

        // Collision
        self.last_collision_magnitude = 0.0;
        self.last_collision_time = f64::NEG_INFINITY;

        // Coasting
        self.is_coasting = false;
        self.coasting_warned = false;
        self.coasting_this_lap = 0;
        self.coasting_clean_laps = 0;
        self.coasting_measured_this_lap = false;
        self.coasting_skip_lap = false;
        self.coasting_recent_laps.clear();
        self.coasting_due = false;
        self.coasting_severe = false;
        self.coasting_first_lap_done = false;

        // The warnings and slides of the last session are not this one's: its lap numbers start again
        self.last_oversteer_warning_lap = 0;
        self.last_understeer_warning_lap = 0;
        self.last_lockup_warning_lap = 0;
        self.last_brake_temp_warning_lap = 0;
        self.last_oversteer_seen_lap = 0;
        self.last_understeer_seen_lap = 0;
        self.last_lockup_seen_lap = 0;
        self.balance_laps.clear();
        self.balance_said_lap.clear();

        // Tyre cliff
        self.tyre_cliff_warned = false;
    }

    /// The last two laps are clearly faster than everything before them.
    fn improved_recently(&self) -> bool {
        let t: Vec<f32> = self.recent_lap_times.iter().copied().collect();
        if t.len() < 4 {
            return false;
        }
        let earlier = t[..t.len() - 2].iter().copied().fold(f32::MAX, f32::min);
        t[t.len() - 1] < earlier - 0.5 && t[t.len() - 2] < earlier - 0.5
    }

    /// Says it as soon as the air is clear, within the wait; otherwise it is dropped. A compliment right after a lap
    /// must not get lost because someone spoke ten seconds ago.
    fn speak_when_clear(&mut self, voice: &'static str, trigger: &'static str, wait_seconds: i32) {
        self.defer(0.0, Deferred::WhenClear { voice, trigger, waited: 0, wait_seconds });
    }

    /// AMS2's kart classes (KartRental, Kart125cc, KartGX390, KartShifter, SuperKart), not Kartcross (a buggy).
    pub fn is_kart(car_class: &str) -> bool {
        let lower = car_class.to_ascii_lowercase();
        !car_class.is_empty() && (lower.starts_with("kart") || lower == "superkart") && !lower.starts_with("kartcross")
    }

    /// Capture a screenshot and send it to Gemini for multimodal analysis, off the caller's thread.
    fn trigger_gemini_live(&mut self, trigger: &str, lap_distance: f32) {
        let (Some(ai), Some(screenshots)) = (self.ai_chat.clone(), self.screenshots.clone()) else {
            return;
        };
        // Only when Gemini really is the provider. Otherwise the call returns an error message that was spoken as
        // coaching, and it makes a useless screenshot at every over- or understeer.
        if !ai.is_configured() || !ai.provider().eq_ignore_ascii_case("gemini") {
            return;
        }
        // The track guide's note for this corner: PitCrew's own knowledge of the place
        let turn: Option<TrackTurn> = if lap_distance >= 0.0 { self.turn_at(lap_distance) } else { None };
        let guide_corner = turn.and_then(|turn| self.corner_coach.as_mut().and_then(|c| c.guide_turn(turn.number)));
        let corner_guide = guide_corner.and_then(|corner| {
            pitcrew_core::coaching::TrackGuides::corner_context_for(&self.track_name, &self.track_variation, corner)
        });
        let lang = self.responses.current_language();
        let prompt = format!(
            "{}\n\n{}",
            match trigger {
                "oversteer_detected" => "The driver is experiencing oversteer. Analyze the situation and give a 1-sentence tip.".to_string(),
                "understeer_detected" => "The driver is experiencing understeer. Analyze the situation and give a 1-sentence tip.".to_string(),
                "collision_major" => "A major collision occurred. What happened? Give a 1-sentence observation.".to_string(),
                other => format!("Trigger '{other}' occurred. Look at the racing situation and provide a brief insight."),
            },
            AiChatService::language_instruction(&lang)
        );
        let (core, game) = (self.core.clone(), self.game_name.clone());
        (self.background.run)(Box::new(move || {
            // Capture a screenshot of the game window (nothing else ever goes to Gemini)
            let Some(id) = screenshots.capture_and_save_game_window(&screenshots.window_title_for(&game)).filter(|id| !id.is_empty())
            else {
                return;
            };
            let Some(image) = screenshots.load_screenshot_bytes(&id) else {
                return;
            };
            let result = ai.chat_with_image("Jack", &prompt, &image, corner_guide.as_deref());
            // Only say a real tip. Error messages of the provider are not coaching.
            let lower = result.to_lowercase();
            let clean = !result.is_empty()
                && !lower.starts_with("error")
                && !lower.contains("failed")
                && !lower.contains("not configured")
                && SpokenLineCheck::in_language(&result, Some(&lang));
            if clean {
                lock(&core).speak(&result, "Jack", "gemini_live_advice", false);
            }
        }));
    }
}

fn lock_pack(manager: &Arc<Mutex<LanguagePackManager>>) -> MutexGuard<'_, LanguagePackManager> {
    manager.lock().unwrap_or_else(std::sync::PoisonError::into_inner)
}

/// `bool.ToString()`.
fn bool_text(value: bool) -> &'static str {
    if value {
        "True"
    } else {
        "False"
    }
}

/// `Enumerable.Average` of floats: summed as doubles, the mean as a float.
fn average(values: &[f32]) -> f32 {
    (values.iter().map(|&v| f64::from(v)).sum::<f64>() / values.len() as f64) as f32
}

/// A tyre pressure as said: kPa (AMS2, LMU) in whole numbers, psi (Assetto Corsa) to a tenth.
fn spoken_pressure(pressure: f32) -> f64 {
    if pressure > 60.0 {
        f64::from(pressure).round_ties_even()
    } else {
        round_to(f64::from(pressure), 1)
    }
}

/// All the damage the game reports, added up (body, engine, the four brakes and corners of the suspension).
fn damage_total(t: &TelemetryData) -> f32 {
    t.aero_damage.max(0.0)
        + t.engine_damage.max(0.0)
        + t.brake_damage.iter().map(|d| d.max(0.0)).sum::<f32>()
        + t.suspension_damage.iter().map(|d| d.max(0.0)).sum::<f32>()
}

/// The most worn tyre (percent worn) and its name as spoken; "" when none is worn.
fn worst_tyre(t: &TelemetryData) -> (f32, String) {
    let names = ["speech.tyre_fl", "speech.tyre_fr", "speech.tyre_rl", "speech.tyre_rr"];
    let mut worst = 0.0f32;
    let mut name = String::new();
    for i in 0..4 {
        let worn = t.tyre_wear[i] * 100.0;
        if worn > worst {
            worst = worn;
            name = L::get(names[i]);
        }
    }
    (worst, name)
}

impl LiveCoaching for CoachingEngine {
    fn carlo_strategy_context(&self) -> Option<String> {
        Some(CoachingEngine::carlo_strategy_context(self)).filter(|s| !s.is_empty())
    }

    fn tyre_wear_per_lap(&self) -> Option<Vec<f32>> {
        Some(self.tyre_wear_per_lap.to_vec())
    }

    fn fuel_per_lap(&self) -> f32 {
        self.fuel_per_lap
    }
}

impl HostCoaching for CoachingEngine {
    fn set_tts_enabled(&mut self, on: bool) {
        CoachingEngine::set_tts_enabled(self, on);
    }

    fn update_replay_viewing(&mut self, t: &TelemetryData, game: &str) -> bool {
        CoachingEngine::update_replay_viewing(self, t, game)
    }

    fn update_spotter(&mut self, t: &TelemetryData) {
        CoachingEngine::update_spotter(self, t);
    }

    fn watch_setup_screen(&mut self, t: &TelemetryData, game: &str) {
        CoachingEngine::watch_setup_screen(self, t, game);
    }

    fn set_drift_mode(&mut self, on: bool) {
        self.drift_mode = on;
    }

    fn set_destruction_mode(&mut self, on: bool) {
        self.destruction_mode = on;
    }

    fn set_rally_mode(&mut self, on: bool) {
        self.rally_mode = on;
    }

    fn analyze_telemetry(&mut self, t: &TelemetryData) {
        CoachingEngine::analyze_telemetry(self, t);
    }
}
