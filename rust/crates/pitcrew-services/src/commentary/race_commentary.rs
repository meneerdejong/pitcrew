//! Port of `RaceCommentary.cs`, the first part: the moments, the session, every frame, the opening and the dedicated
//! server's events. The rest of that file is in [`race`](super::race), [`field`](super::field),
//! [`player`](super::player), [`quiet`](super::quiet), [`flags`](super::flags) and [`speaking`](super::speaking).

use std::collections::{HashMap, HashSet, VecDeque};
use std::rc::Rc;

use pitcrew_core::championship::dotnet::eq_ignore_case;
use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::coaching::session_memory::SessionMemory;
use pitcrew_core::coaching::spoken_names::SpokenNames;
use pitcrew_core::coaching::track_history::TrackHistory;
use pitcrew_core::models::{
    FlagColour, GameState, PitMode, RaceState, SessionState, TelemetryData,
};

use super::clock::{self, Ticks, NEVER};
use super::narrative::DriverStory;
use super::quiet::AiAsk;
use super::speaking::{Arg, EdReply};
use super::stand_ins::*;
use super::story::Call;

/// Fred, the commentator (Fred and Ed until 23 October 2026). He covers the race as on television: the start, who
/// passes whom, where the fights are, who is in trouble, who pits, retires and wins. That goes for every driver; the
/// player is one of them and is named like the rest, in the third person. He talks about the race, not to the
/// player: coaching is Jack's and Carlo's.
///
/// Fred brings the moment and often says the analysis after it: why it happened and what it means, with numbers
/// (pace, gaps, grid slot, laps in the lead). Those second sentences are still called "..._ed".
///
/// Everything that happens first becomes a moment, with a priority and a shelf life. When the air is clear Fred says
/// the most important one that is still news. Routine (a midfield fight, a pit stop, the order) only comes up when
/// Fred has been quiet for a while.
pub struct RaceCommentary {
    pub(super) lines: Rc<dyn PhraseBook>,
    pub(super) air: Rc<dyn Air>,
    pub(super) random: Box<dyn CommentaryRandom>,
    pub(super) tracker: Option<Rc<dyn FieldTracker>>,

    /// The clock, in seconds, forward only. A simulation gives the game's time here.
    pub clock: Box<dyn Fn() -> f64>,
    /// The corner at a place in the lap ("Turn 5"), or "" when there is none.
    pub corner_name: Option<Box<dyn Fn(f32) -> String>>,
    /// A separate spectator instance may observe game replays; live instances still reject them.
    pub replay_viewing: bool,
    /// Commentary mode (`CoachingEngine.BroadcastMode`): Fred as one running story, with Jack and Carlo silent. The
    /// routine comes after a breath, the race order every 40 s, a story from the booth after 6 s of quiet, and once
    /// the booth's stories are told the race as it stands fills the gap.
    pub continuous: bool,
    /// The name the player chose to be called (the PitCrew display name); empty: the game's name.
    pub player_spoken_name: String,
    /// Fred's line for a quiet spell, worded by the AI; `None` when the driver has the AI lines off.
    pub ai_colour: Option<Box<dyn AiColour>>,
    /// What the AI line did: asked, answered after, spoken, dropped and why (the C# `AiLog` event).
    pub ai_log: Option<AiLog>,
    pub(super) watch_intro_said: bool,

    // Moments
    pub(super) moments: Vec<Moment>,
    pub(super) next_moment_id: u64,
    pub(super) last_fred: Ticks,
    pub(super) said_at: HashMap<String, Ticks>,
    pub(super) recent_lines: VecDeque<String>,
    pub(super) mentioned: HashMap<String, Ticks>,

    // Session
    pub(super) session: SessionState,
    pub(super) track: String,
    pub(super) track_short: String,
    pub(super) car: String,
    pub(super) car_spoken: String,
    pub(super) laps_in_event: i32,
    pub(super) player: String,
    pub(super) position: i32,

    // Race
    pub(super) leader: String,
    /// The new leader Fred already names (a pass or a retirement): no second line then.
    pub(super) lead_explained: String,
    pub(super) last_race_state: RaceState,
    pub(super) start_seen: bool,
    pub(super) race_running: bool,
    pub(super) race_over: bool,
    pub(super) lap_one_said: bool,
    pub(super) final_lap_said: bool,
    pub(super) player_finished: bool,
    pub(super) leader_laps: i32,
    pub(super) winner: String,
    pub(super) winner_class: String,
    pub(super) finishers: Vec<FinishEvent>,
    pub(super) last_update: Ticks,
    pub(super) update_turn: i32,
    pub(super) last_lead_gap: Option<(String, String, f32)>,
    pub(super) start_mover: Option<(String, i32)>,
    pub(super) start_loser: Option<(String, i32)>,
    pub(super) race_start_at: Ticks,

    // The player
    pub(super) stable_pos: i32,
    pub(super) candidate_pos: i32,
    pub(super) announced_pos: i32,
    pub(super) candidate_since: Ticks,
    pub(super) position_said: Ticks,
    pub(super) last_other: String,
    pub(super) last_pit_mode: PitMode,
    /// The lap's valid flag on the frame before; `None` until the first frame of the session.
    pub(super) prev_lap_valid: Option<bool>,
    pub(super) last_speed: f32,
    /// Where the car was on the frame before (x, z), to tell a restart's jump from a stop.
    pub(super) last_pos: (f32, f32),
    pub(super) stall_said: bool,
    pub(super) player_best: f32,
    pub(super) last_player_event: Ticks,
    pub(super) last_player_kind: String,
    pub(super) player_class: String,
    pub(super) player_class_multi: bool,
    pub(super) player_rank: i32,
    pub(super) player_grid_rank: i32,
    pub(super) player_field_size: i32,
    /// Why the places gained since the last announcement were gained (`FieldTracker::why_lost_place`).
    pub(super) pass_cause: Option<String>,
    pub(super) pass_cause_name: String,
    /// Who was ahead of the player (his class) while his place held: the cars a gain went past.
    pub(super) ahead_of_player: HashSet<String>,

    // Track
    pub(super) last_flag: FlagColour,
    pub(super) last_flag_said: Ticks,
    pub(super) caution_said: bool,
    pub(super) raining: bool,
    pub(super) last_incident: Option<(String, i32, Ticks)>,

    // The dedicated server
    pub(super) server_events: VecDeque<ServerEvent>,
    pub(super) server_feed_until: Ticks,

    // The field
    /// When Fred last called a fight (this pair, for this place).
    pub(super) battle_said: HashMap<String, Ticks>,
    pub(super) stories_told: HashMap<String, Ticks>,
    pub(super) front_gap_said: Option<f32>,
    pub(super) class_turn: i32,

    // Quiet spells
    pub(super) track_raw: String,
    pub(super) record_track: Option<TrackRecord>,
    pub(super) record_car: Option<TrackRecord>,
    pub(super) history_facts: Vec<String>,
    pub(super) filler_said: HashSet<String>,
    pub(super) last_filler: Ticks,
    pub(super) filler_turn: i32,
    pub(super) last_race_here: Option<SessionMemory>,
    pub(super) ai_ask: Option<AiAsk>,
    pub(super) ai_session: AiCancel,
    pub(super) quiet_spells: i32,
    pub(super) ai_requests: VecDeque<Ticks>,

    /// Per line the variants used last, so Fred does not say the same sentence three times with other names.
    pub(super) recent_templates: HashMap<String, VecDeque<String>>,

    // The narrative (RaceCommentary.Narrative.cs)
    pub(super) stories: Vec<(String, DriverStory)>,
    pub(super) next_story_id: u64,
    pub(super) race_events: VecDeque<String>,
    pub(super) last_narrative_tick: Ticks,
    pub(super) last_stint_story: Ticks,
    pub(super) last_recovery_story: Ticks,
    pub(super) race_elapsed: Option<f64>,
    pub(super) race_remaining: Option<f64>,
    pub(super) race_rain: Option<f32>,
    pub(super) race_track_temperature: Option<f32>,
    pub(super) race_hour: i32,
    pub(super) closing_phase: i32,
    pub(super) narrative_turn: i32,
    pub(super) stint_turn: i32,
    pub(super) story_leader: String,
    pub(super) temperature_baseline: Option<f32>,

    // The story (RaceCommentary.Story.cs)
    pub(super) call: Option<Call>,
    pub(super) player_call: String,
    pub(super) next_weather_talk: Ticks,
    pub(super) weather_said_at: Ticks,
    pub(super) weather_said: Option<(f32, f32, i32)>,
    /// The call confirmed this many times in a row: then it is said less often.
    pub(super) call_holds: i32,
    pub(super) halfway_said: bool,
    pub(super) laps_to_go_said: i32,
    pub(super) minutes_to_go_said: f64,
}

/// Who hears what the AI line did (the C# `Action<string>` of `AiLog`).
pub type AiLog = Box<dyn FnMut(&str)>;

/// What there is to say, how important, and how long it stays news.
#[derive(Debug, Clone)]
pub(super) struct Moment {
    pub(super) id: u64,
    pub(super) key: String,
    pub(super) priority: i32,
    pub(super) routine: bool,
    pub(super) created: Ticks,
    pub(super) not_before: Ticks,
    pub(super) expires: Ticks,
    pub(super) deliver: Deliver,
    /// What it is about, shared with the other coaches (`SpeechTopics`): said by one of them, it is dropped.
    pub(super) topic: Option<String>,
}

/// A moment waiting to be said, for whoever wants to look at the queue (a simulator, a test).
#[derive(Debug, Clone, PartialEq)]
pub struct PendingMoment {
    pub key: String,
    pub priority: i32,
    pub routine: bool,
    /// Seconds on the commentary's clock.
    pub created: f64,
    pub not_before: f64,
    pub expires: f64,
    pub topic: Option<String>,
}

/// An argument of a line that is read when the line is said, as the C# closures read it: the player's name and
/// place of that moment, not of the moment the line was queued.
#[derive(Debug, Clone)]
pub(super) enum Late {
    Now(Arg),
    /// `Me()`.
    Me,
    /// `PlayerPos(_playerRank > 0 ? _playerRank : _position)`.
    PlayerPos,
    /// `_trackShort`.
    TrackShort,
}

/// What a moment says when its turn comes: the C# `Func<bool> Deliver`, with what the closure captured.
#[derive(Debug, Clone)]
pub(super) enum Deliver {
    /// `Fred(say_as, [AtCorner](Line(line, args)), Ed(chance, trigger, args))`.
    Plain {
        say_as: String,
        line: String,
        args: Vec<Late>,
        corner: Option<f32>,
        ed: Option<(f64, String, Vec<Late>)>,
    },
    WatchIntro {
        field: Vec<String>,
        classes: Vec<String>,
        game_name: String,
        live: bool,
        on_grid: bool,
    },
    Start {
        pole: String,
        grid: i32,
    },
    StartReport,
    NewLeader {
        leader: String,
        previous: String,
    },
    LapOne,
    FinalLap,
    ClassWin {
        driver: String,
        class: String,
    },
    Win {
        e: FinishEvent,
        laps: i32,
    },
    Podium {
        p2: FinishEvent,
        p3: FinishEvent,
    },
    Wrap,
    PlayerFinish {
        grid: i32,
    },
    Overtake {
        e: OvertakeEvent,
        lead: bool,
        routine: bool,
    },
    Battle {
        e: BattleEvent,
        front: bool,
    },
    FastestClass {
        e: FastestLapEvent,
    },
    Fastest {
        e: FastestLapEvent,
        trigger: String,
        routine: bool,
    },
    Retired {
        e: DriverEvent,
    },
    Collision {
        e: IncidentEvent,
        who: Arg,
        other: Arg,
        pos: Arg,
        crash: bool,
        trigger: String,
    },
    RaceUpdate,
    Timesheet,
    PlayerPosition {
        at: f32,
    },
    PersonalBest {
        lap_time: f32,
        previous: f32,
    },
    RuleFiller,
    AiLine {
        persona: String,
        text: String,
        asked_at: Ticks,
    },
    FlagYellow {
        trigger: String,
        double: bool,
    },
    FlagRed,
    StoryRecovery {
        name: String,
        story: u64,
        from: i32,
        rank: i32,
        recovered: i32,
    },
    StoryStint {
        picked: String,
    },
    Phase {
        trigger: String,
        count: Option<i32>,
    },
    Call,
    PlayerCall,
    WeatherTalk {
        air: f32,
        track: f32,
        rain: f32,
        rain_state: i32,
    },
}

/// Something the dedicated server saw and the telemetry does not know (for sure): who hit whom, who was penalised
/// for cutting, who the race director threw out, who lost the connection. Kind: contact, crash, track_limits,
/// kicked, left.
#[derive(Debug, Clone, PartialEq)]
pub struct ServerEvent {
    pub kind: String,
    pub driver: String,
    pub other: Option<String>,
}

/// A PitCrew lap record (the server's track leaderboard): who, in which car, the time, and whether it is the
/// player's own.
#[derive(Debug, Clone, PartialEq)]
pub struct TrackRecord {
    pub driver: String,
    pub car: String,
    pub lap_time: f32,
    pub own: bool,
}

/// How Fred opens a race he joins while it is already on screen (`ReplayCoachSession`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum WatchIntro {
    /// No opening: the same replay again after a scrub or a pause, or a restart.
    #[default]
    None,
    /// A replay: where we are and how the race stands, not "live".
    Replay,
    /// Another car live, in commentary mode: "live in RaceRoom", and how the race stands.
    Live,
}

/// How long Fred is quiet before routine comes up (seconds).
const ROUTINE_GAP: f64 = 14.0;
/// The order of the race, about this often (seconds).
const RACE_UPDATE_INTERVAL: f64 = 150.0;

impl RaceCommentary {
    /// `new RaceCommentary(lines, air, seed)`: the random numbers of `new Random(seed)`.
    pub fn with_seed(lines: Rc<dyn PhraseBook>, air: Rc<dyn Air>, seed: i32) -> Self {
        Self::new(lines, air, Box::new(DotNetRandom::new(seed)))
    }

    /// `new RaceCommentary(lines, air)` with the random numbers the caller gives (the C# takes
    /// `ReplayMode.NewRandom()`).
    pub fn new(
        lines: Rc<dyn PhraseBook>,
        air: Rc<dyn Air>,
        random: Box<dyn CommentaryRandom>,
    ) -> Self {
        RaceCommentary {
            lines,
            air,
            random,
            tracker: None,
            clock: Box::new(|| 0.0),
            corner_name: None,
            replay_viewing: false,
            continuous: false,
            player_spoken_name: String::new(),
            ai_colour: None,
            ai_log: None,
            watch_intro_said: false,
            moments: Vec::new(),
            next_moment_id: 0,
            last_fred: NEVER,
            said_at: HashMap::new(),
            recent_lines: VecDeque::new(),
            mentioned: HashMap::new(),
            session: SessionState::Invalid,
            track: String::new(),
            track_short: String::new(),
            car: String::new(),
            car_spoken: String::new(),
            laps_in_event: 0,
            player: String::new(),
            position: 0,
            leader: String::new(),
            lead_explained: String::new(),
            last_race_state: RaceState::Invalid,
            start_seen: false,
            race_running: false,
            race_over: false,
            lap_one_said: false,
            final_lap_said: false,
            player_finished: false,
            leader_laps: 0,
            winner: String::new(),
            winner_class: String::new(),
            finishers: Vec::new(),
            last_update: NEVER,
            update_turn: 0,
            last_lead_gap: None,
            start_mover: None,
            start_loser: None,
            race_start_at: NEVER,
            stable_pos: 0,
            candidate_pos: 0,
            announced_pos: 0,
            candidate_since: NEVER,
            position_said: NEVER,
            last_other: String::new(),
            last_pit_mode: PitMode::None,
            prev_lap_valid: None,
            last_speed: 0.0,
            last_pos: (0.0, 0.0),
            stall_said: false,
            player_best: 0.0,
            last_player_event: NEVER,
            last_player_kind: String::new(),
            player_class: String::new(),
            player_class_multi: false,
            player_rank: 0,
            player_grid_rank: 0,
            player_field_size: 0,
            pass_cause: None,
            pass_cause_name: String::new(),
            ahead_of_player: HashSet::new(),
            last_flag: FlagColour::None,
            last_flag_said: NEVER,
            caution_said: false,
            raining: false,
            last_incident: None,
            server_events: VecDeque::new(),
            server_feed_until: NEVER,
            battle_said: HashMap::new(),
            stories_told: HashMap::new(),
            front_gap_said: None,
            class_turn: 0,
            track_raw: String::new(),
            record_track: None,
            record_car: None,
            history_facts: Vec::new(),
            filler_said: HashSet::new(),
            last_filler: NEVER,
            filler_turn: 0,
            last_race_here: None,
            ai_ask: None,
            ai_session: AiCancel::new(),
            quiet_spells: 0,
            ai_requests: VecDeque::new(),
            recent_templates: HashMap::new(),
            stories: Vec::new(),
            next_story_id: 0,
            race_events: VecDeque::new(),
            last_narrative_tick: NEVER,
            last_stint_story: NEVER,
            last_recovery_story: NEVER,
            race_elapsed: None,
            race_remaining: None,
            race_rain: None,
            race_track_temperature: None,
            race_hour: -1,
            closing_phase: 0,
            narrative_turn: 0,
            stint_turn: 0,
            story_leader: String::new(),
            temperature_baseline: None,
            call: None,
            player_call: String::new(),
            next_weather_talk: NEVER,
            weather_said_at: NEVER,
            weather_said: None,
            call_holds: 0,
            halfway_said: false,
            laps_to_go_said: i32::MAX,
            minutes_to_go_said: f64::MAX,
        }
    }

    /// `Now`: the clock, in ticks.
    pub(super) fn now(&self) -> Ticks {
        clock::ticks((self.clock)())
    }

    /// Drop speech and in-flight answers at pause, seek or leaving the replay.
    pub fn suspend(&mut self) {
        self.moments.clear();
        self.ai_session.cancel();
        self.ai_session = AiCancel::new();
        self.ai_ask = None;
    }

    pub(super) fn routine_gap(&self) -> f64 {
        if self.continuous {
            5.0
        } else {
            ROUTINE_GAP
        }
    }

    pub(super) fn race_update_interval(&self) -> f64 {
        if self.continuous {
            40.0
        } else {
            RACE_UPDATE_INTERVAL
        }
    }

    pub(super) fn is_race(&self) -> bool {
        matches!(
            self.session,
            SessionState::Race | SessionState::FormationLap
        )
    }

    /// Connects the tracker of the field. Its events come in through `on_overtake`, `on_battle` and the others,
    /// called by whoever updates the tracker (the C# subscribes to its events here).
    pub fn attach(&mut self, tracker: Rc<dyn FieldTracker>) {
        self.tracker = Some(tracker);
    }

    /// `tracker.OnOvertake`.
    pub fn on_overtake(&mut self, e: &OvertakeEvent) {
        self.overtake_in_field(e);
        let class = if e.class.is_empty() {
            String::new()
        } else {
            format!("{} class ", e.class)
        };
        let fact = format!(
            "Observed pass: {} passed {} for {}P{}.",
            self.booth_name(&e.overtaker_name),
            self.booth_name(&e.passed_name),
            class,
            e.new_position
        );
        self.race_event(fact);
    }

    /// `tracker.OnBattle`.
    pub fn on_battle(&mut self, e: &BattleEvent) {
        self.battle_in_field(e);
    }

    /// `tracker.OnFastestLap`.
    pub fn on_fastest_lap(&mut self, e: &FastestLapEvent) {
        self.fastest_lap(e);
    }

    /// `tracker.OnDriverRetired`.
    pub fn on_driver_retired(&mut self, e: &DriverEvent) {
        self.retired(e);
        let fact = format!(
            "{} retired during this observed segment.",
            self.booth_name(&e.driver_name)
        );
        self.race_event(fact);
    }

    /// `tracker.OnDriverPitting`.
    pub fn on_driver_pitting(&mut self, e: &DriverEvent) {
        self.pitting_in_field(e);
    }

    /// `tracker.OnDriverLeftPits`.
    pub fn on_driver_left_pits(&mut self, e: &DriverEvent) {
        self.left_pits_in_field(e);
    }

    /// `tracker.OnIncident`.
    pub fn on_incident(&mut self, e: &IncidentEvent) {
        self.incident(e);
        let with = if e.other_name.is_empty() {
            String::new()
        } else {
            format!(" with {}", self.booth_name(&e.other_name))
        };
        let fact = format!(
            "Observed {}: {}{}.",
            e.kind,
            self.booth_name(&e.driver_name),
            with
        );
        self.race_event(fact);
    }

    /// `tracker.OnDriverFinished`.
    pub fn on_driver_finished(&mut self, e: &FinishEvent) {
        self.finished(e);
    }

    /// `tracker.OnLeaderLap`: the leader is over the line, with the number of the lap he just finished.
    pub fn on_leader_lap(&mut self, lap: i32) {
        self.leader_lap(lap);
    }

    pub(super) fn field(&self) -> Rc<[Driver]> {
        match &self.tracker {
            Some(t) => t.field(),
            None => Rc::from(Vec::new()),
        }
    }

    pub(super) fn multiclass(&self) -> bool {
        self.tracker.as_ref().is_some_and(|t| t.multiclass())
    }

    /// The class of the overall leader: its leader leads the race, the leaders of the other classes lead their class.
    pub(super) fn top_class(&self) -> String {
        self.field()
            .first()
            .map(|d| d.class.clone())
            .unwrap_or_default()
    }

    /// The cars of one class (in a single-class race: all), in order.
    pub(super) fn class_field(&self, cls: &str) -> Vec<Driver> {
        let field = self.field();
        if !self.multiclass() {
            return field.to_vec();
        }
        let mut cars: Vec<Driver> = field.iter().filter(|d| d.class == cls).cloned().collect();
        cars.sort_by_key(|d| d.class_position);
        cars
    }

    /// A driver's place that counts: in the class in a multiclass race.
    pub(super) fn rank(d: &Driver) -> i32 {
        if d.class_position > 0 {
            d.class_position
        } else {
            d.position
        }
    }

    /// The player's class and place in it, from the telemetry (works before the tracker has seen a lap).
    pub(super) fn player_rank_of(t: &TelemetryData) -> (String, i32, bool) {
        let active: Vec<_> = t
            .participants
            .iter()
            .filter(|p| p.is_active && !p.name.is_empty() && p.race_position > 0)
            .collect();
        let mut classes: Vec<&str> = Vec::new();
        for p in &active {
            if !p.car_class.is_empty() && !classes.contains(&p.car_class.as_str()) {
                classes.push(&p.car_class);
            }
        }
        let multi = classes.len() >= 2;
        let cls = t.car_class.clone();
        if !multi || cls.is_empty() || t.position <= 0 {
            return (String::new(), t.position, false);
        }
        let ahead = active
            .iter()
            .filter(|p| p.race_position < t.position && p.car_class == cls)
            .count() as i32;
        (cls, 1 + ahead, true)
    }

    /// `PlayerPos(rank)`: the player's place, with the class in a multiclass race.
    pub(super) fn player_pos(&self, rank: i32) -> Arg {
        Arg::Pos(
            rank,
            if self.player_class_multi {
                self.player_class.clone()
            } else {
                String::new()
            },
        )
    }

    pub(super) fn has_field(&self) -> bool {
        self.tracker.as_ref().is_some_and(|t| t.has_field())
    }

    pub(super) fn has_race_leader(&self) -> bool {
        self.field().first().is_some_and(|d| d.position == 1)
    }

    // ═══════════════════════════════════════════════════════════════
    // The AMS2 dedicated server (Ams2ServerFeed)
    // ═══════════════════════════════════════════════════════════════

    /// The player's name as the game gives it; the feed looks him up on the server.
    pub fn player_name(&self) -> &str {
        &self.player
    }

    /// From the feed: handled at the next telemetry frame. (The C# takes it from the feed's own thread; here the
    /// caller brings it to the commentary's thread.)
    pub fn post_server_event(&mut self, e: ServerEvent) {
        self.server_events.push_back(e);
    }

    /// The feed is alive: then contact comes from the server (certain, with both names) and not from the tracker's
    /// guess, or the same touch is heard twice.
    pub fn server_feed_alive(&mut self, valid_for_seconds: f64) {
        self.server_feed_until = self.now() + clock::ticks(valid_for_seconds);
    }

    pub(super) fn server_feed_active(&self) -> bool {
        self.now() < self.server_feed_until
    }

    pub(super) fn who_named(&self, name: &str) -> Arg {
        if !self.player.is_empty() && eq_ignore_case(name, &self.player) {
            self.me()
        } else {
            Arg::Who(name.to_string())
        }
    }

    fn position_of(&self, name: &str) -> i32 {
        self.field()
            .iter()
            .find(|d| eq_ignore_case(&d.name, name))
            .map(Self::rank)
            .unwrap_or(0)
    }

    fn drain_server_events(&mut self) {
        while let Some(e) = self.server_events.pop_front() {
            if !self.is_race() || self.race_over {
                continue;
            }
            let me = self.me();
            let player_involved = self.who_named(&e.driver) == me
                || e.other.as_deref().is_some_and(|o| self.who_named(o) == me);
            match (e.kind.as_str(), &e.other) {
                ("contact" | "crash", Some(other_name)) => {
                    // The player's own was just said (Jack or Fred on his own contact).
                    if player_involved && clock::seconds(self.now() - self.last_player_event) < 20.0
                    {
                        continue;
                    }
                    let crash = e.kind == "crash";
                    let trigger = if crash {
                        "incident_crash"
                    } else {
                        "incident_contact"
                    };
                    let who = self.who_named(&e.driver);
                    let other = self.who_named(other_name);
                    let pos = Arg::Pos(self.position_of(&e.driver), String::new());
                    let place = match &pos {
                        Arg::Pos(value, _) => *value,
                        _ => 0,
                    };
                    self.last_incident = Some((e.driver.clone(), place, self.now()));
                    let third = if crash { Arg::Int(2) } else { pos };
                    self.add(
                        &format!("incident:{}", e.driver),
                        if crash { 9 } else { 8 },
                        false,
                        12.0,
                        Deliver::Plain {
                            say_as: trigger.to_string(),
                            line: trigger.to_string(),
                            args: vec![
                                Late::Now(who.clone()),
                                Late::Now(other.clone()),
                                Late::Now(third),
                            ],
                            corner: None,
                            ed: Some((
                                0.7,
                                format!("{trigger}_ed"),
                                vec![Late::Now(who), Late::Now(other)],
                            )),
                        },
                        0.0,
                        None,
                    );
                }
                ("track_limits", _) => {
                    let who = self.who_named(&e.driver);
                    let pos = Arg::Pos(self.position_of(&e.driver), String::new());
                    self.add(
                        &format!("limits:{}", e.driver),
                        4,
                        true,
                        15.0,
                        Deliver::plain(
                            "track_limits_other",
                            vec![Late::Now(who), Late::Now(pos)],
                            None,
                        ),
                        0.0,
                        None,
                    );
                }
                ("kicked", _) => {
                    let who = self.who_named(&e.driver);
                    self.add(
                        &format!("kicked:{}", e.driver),
                        8,
                        false,
                        30.0,
                        Deliver::plain(
                            "race_director_kick",
                            vec![Late::Now(who.clone())],
                            Some((0.8, "race_director_kick_ed", vec![Late::Now(who)])),
                        ),
                        0.0,
                        None,
                    );
                }
                ("left", _) => {
                    if player_involved {
                        continue;
                    }
                    let who = self.who_named(&e.driver);
                    let pos = Arg::Pos(self.position_of(&e.driver), String::new());
                    self.add(
                        &format!("left:{}", e.driver),
                        5,
                        false,
                        20.0,
                        Deliver::plain(
                            "driver_disconnected",
                            vec![Late::Now(who), Late::Now(pos)],
                            None,
                        ),
                        0.0,
                        None,
                    );
                }
                _ => {}
            }
        }
    }

    /// The opening of a watched race was said (`ReplayCoachSession`: not again after a scrub).
    pub fn watch_intro_said(&self) -> bool {
        self.watch_intro_said
    }

    /// New session: everything back to the start, and Fred opens the broadcast.
    ///
    /// `quiet_intro`: the same session again within moments (a restart): everything starts over, no new welcome.
    /// `watch_intro`: a race joined on screen (a replay, another car live): Fred opens with how it stands instead.
    pub fn start_session(
        &mut self,
        t: &TelemetryData,
        game_name: &str,
        quiet_intro: bool,
        watch_intro: WatchIntro,
    ) {
        self.moments.clear();
        self.last_fred = NEVER;
        self.said_at.clear();
        self.recent_lines.clear();
        self.mentioned.clear();
        self.battle_said.clear();
        self.recent_templates.clear();

        self.session = t.session_state;
        let (track, track_short) = self.track_label(t);
        self.track = track;
        self.track_short = track_short;
        if t.track_name != self.track_raw {
            self.record_track = None;
            self.record_car = None;
        }
        self.track_raw = t.track_name.clone();
        self.history_facts = TrackHistory::facts(
            &t.track_name,
            &t.track_variation,
            &self.lines.current_language(),
        );
        self.filler_said.clear();
        self.last_filler = self.now();
        self.filler_turn = self.random.next_max(4);
        // The AI line of the last session is about that one
        self.ai_session.cancel();
        self.ai_session = AiCancel::new();
        self.ai_ask = None;
        self.quiet_spells = 0;
        self.ai_requests.clear();
        self.reset_narrative();
        self.reset_story();
        self.car = t.car_name.clone();
        self.car_spoken = SpokenNames::car(&t.car_name, &t.car_display_name); // `car` stays the key (records, same car)
        self.laps_in_event = t.laps_in_event as i32;
        self.player = t.player_name.clone();
        self.position = t.position;

        self.last_race_state = t.race_state;
        self.race_running = self.is_race() && t.race_state == RaceState::Racing;
        self.start_seen = self.race_running;
        self.race_over = false;
        self.lap_one_said = false;
        self.final_lap_said = false;
        self.player_finished = false;
        self.race_start_at = NEVER;
        self.start_mover = None;
        self.start_loser = None;
        self.leader_laps = 0;
        self.leader.clear();
        self.lead_explained.clear();
        self.winner.clear();
        self.winner_class.clear();
        self.finishers.clear();
        self.last_update = self.now();
        self.update_turn = 0;
        self.stories_told.clear();
        self.last_lead_gap = None;

        self.stable_pos = 0;
        self.candidate_pos = 0;
        self.announced_pos = 0;
        self.pass_cause = None;
        self.position_said = NEVER;
        self.last_other.clear();
        self.last_pit_mode = t.pit_mode;
        self.prev_lap_valid = None;
        self.last_speed = 0.0;
        self.last_pos = (0.0, 0.0);
        self.stall_said = false;
        self.player_best = 0.0;
        self.last_player_event = NEVER;
        self.last_player_kind.clear();

        self.last_flag = t.highest_flag;
        self.last_flag_said = NEVER;
        self.caution_said = false;
        self.raining = t.rain_density > 0.1;
        self.last_incident = None;

        // A race already running on screen (a replay, another car live): the start was never seen, but the race is
        // on. The leader's laps so far count and the opening lap's quiet is filled at once.
        self.watch_intro_said = false;
        if self.replay_viewing && self.race_running {
            self.leader_laps = t
                .participants
                .iter()
                .find(|p| p.is_active && p.race_position == 1)
                .map(|p| p.laps_completed)
                .unwrap_or(0);
            self.race_start_at = self.now() - clock::ticks(super::quiet::OPENING_LAP_QUIET_FROM);
        }

        if watch_intro != WatchIntro::None {
            self.queue_watch_intro(t, game_name, watch_intro == WatchIntro::Live);
        } else if !quiet_intro {
            self.speak_intro(t, game_name);
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Every frame
    // ═══════════════════════════════════════════════════════════════

    /// Every frame, also on the formation lap and in the pits: looks at what happens and makes moments of it.
    pub fn observe(&mut self, t: &TelemetryData) {
        let now = self.now();
        if t.game_state != GameState::IngamePlaying
            && !(self.replay_viewing
                && matches!(
                    t.game_state,
                    GameState::IngameReplay | GameState::FrontEndReplay
                ))
        {
            return;
        }

        self.session = t.session_state;
        if !t.player_name.is_empty() {
            self.player = t.player_name.clone();
        }
        self.position = t.position;
        self.moments.retain(|m| m.expires > now);
        self.drain_server_events();

        // The weather
        if !self.raining && t.rain_density > 0.1 {
            self.add(
                "weather",
                5,
                false,
                30.0,
                Deliver::plain(
                    "rain_start",
                    vec![Late::TrackShort],
                    Some((0.8, "rain_start_ed", vec![])),
                ),
                0.0,
                None,
            );
        } else if self.raining && t.rain_density < 0.05 {
            self.add(
                "weather",
                5,
                false,
                30.0,
                Deliver::plain(
                    "rain_stop",
                    vec![Late::TrackShort],
                    Some((0.7, "rain_stop_ed", vec![])),
                ),
                0.0,
                None,
            );
        }
        self.watch_flags(t, now);
        let player_data = !(self.replay_viewing && t.viewing_other_car);
        if player_data {
            self.watch_player_on_track(t, now);
        }
        self.raining = if self.raining {
            t.rain_density >= 0.05
        } else {
            t.rain_density > 0.1
        };

        if !self.is_race() {
            self.watch_timesheet(now);
            return;
        }

        self.watch_start(t);
        self.watch_leader();
        if player_data {
            self.watch_player_position(t, now);
            self.watch_player_pit(t);
            self.watch_player_finish(t);
            self.watch_final_lap_without_field(t);
        }
        self.watch_narrative(t, now);
        self.watch_story(t, now);
        self.watch_race_update(now);
        self.watch_quiet(now, t.laps_completed);
        self.watch_ai_colour(now);
    }

    /// In the coaches' order of precedence: when the air is clear, Fred says the most important moment that is
    /// still news. True when he said something.
    pub fn speak_next(&mut self) -> bool {
        if self.moments.is_empty() || !self.air.is_clear() {
            return false;
        }
        let now = self.now();
        let routine_ok = clock::seconds(now - self.last_fred) >= self.routine_gap();

        let mut ready: Vec<Moment> = self
            .moments
            .iter()
            .filter(|m| m.not_before <= now && m.expires > now && (routine_ok || !m.routine))
            .cloned()
            .collect();
        // by priority, the newest first; a stable sort as LINQ's
        ready.sort_by(|a, b| b.priority.cmp(&a.priority).then(b.created.cmp(&a.created)));

        for m in ready {
            self.moments.retain(|x| x.id != m.id);
            if let Some(topic) = &m.topic {
                if self.air.taken(topic, "Fred") {
                    continue;
                }
            }
            if self.deliver(m.deliver) {
                if let Some(topic) = &m.topic {
                    self.air.claim(topic, "Fred");
                }
                return true;
            }
        }
        false
    }

    /// The moments waiting, in the order they were queued.
    pub fn pending_moments(&self) -> Vec<PendingMoment> {
        self.moments
            .iter()
            .map(|m| PendingMoment {
                key: m.key.clone(),
                priority: m.priority,
                routine: m.routine,
                created: clock::seconds(m.created),
                not_before: clock::seconds(m.not_before),
                expires: clock::seconds(m.expires),
                topic: m.topic.clone(),
            })
            .collect()
    }

    #[allow(clippy::too_many_arguments)]
    pub(super) fn add(
        &mut self,
        key: &str,
        priority: i32,
        routine: bool,
        life_seconds: f64,
        deliver: Deliver,
        delay_seconds: f64,
        topic: Option<String>,
    ) {
        let now = self.now();
        self.moments.retain(|m| m.key != key);
        let id = self.next_moment_id;
        self.next_moment_id += 1;
        self.moments.push(Moment {
            id,
            key: key.to_string(),
            priority,
            routine,
            created: now,
            not_before: now + clock::ticks(delay_seconds),
            expires: now + clock::ticks(delay_seconds + life_seconds),
            deliver,
            topic,
        });
        if self.moments.len() > 16 {
            // the least important, the oldest of those
            let mut drop = 0;
            for (i, m) in self.moments.iter().enumerate() {
                let d = &self.moments[drop];
                if (m.priority, m.created) < (d.priority, d.created) {
                    drop = i;
                }
            }
            self.moments.remove(drop);
        }
    }

    pub(super) fn resolve_late(&self, args: &[Late]) -> Vec<Arg> {
        args.iter()
            .map(|a| match a {
                Late::Now(arg) => arg.clone(),
                Late::Me => self.me(),
                Late::PlayerPos => self.player_pos(if self.player_rank > 0 {
                    self.player_rank
                } else {
                    self.position
                }),
                Late::TrackShort => Arg::Text(self.track_short.clone()),
            })
            .collect()
    }

    /// Runs what the C# closure of a moment runs.
    fn deliver(&mut self, deliver: Deliver) -> bool {
        match deliver {
            Deliver::Plain {
                say_as,
                line,
                args,
                corner,
                ed,
            } => {
                let args = self.resolve_late(&args);
                let mut text = self.line(&line, &args);
                if let Some(at) = corner {
                    text = self.at_corner(text, at);
                }
                let reply = match ed {
                    Some((chance, trigger, ed_args)) => {
                        let ed_args = self.resolve_late(&ed_args);
                        self.ed(chance, &trigger, ed_args)
                    }
                    None => None,
                };
                self.fred(&say_as, text, reply)
            }
            Deliver::WatchIntro {
                field,
                classes,
                game_name,
                live,
                on_grid,
            } => self.say_watch_intro(&field, &classes, &game_name, live, on_grid),
            Deliver::Start { pole, grid } => self.say_start(&pole, grid),
            Deliver::StartReport => self.start_report(),
            Deliver::NewLeader { leader, previous } => self.say_new_leader(&leader, &previous),
            Deliver::LapOne => self.lap_one_summary(),
            Deliver::FinalLap => self.final_lap(),
            Deliver::ClassWin { driver, class } => {
                let text = self.line("class_win", &[Arg::Who(driver.clone()), Arg::Text(class)]);
                let ed = self.ed(0.5, "race_win_plain_ed", vec![Arg::Who(driver)]);
                self.fred("class_win", text, ed)
            }
            Deliver::Win { e, laps } => self.say_win(&e, laps),
            Deliver::Podium { p2, p3 } => self.say_podium(&p2, &p3),
            Deliver::Wrap => self.race_wrap(),
            Deliver::PlayerFinish { grid } => self.say_player_finish(grid),
            Deliver::Overtake { e, lead, routine } => self.say_overtake(&e, lead, routine),
            Deliver::Battle { e, front } => {
                (front || self.cooldown("battle", 45.0))
                    && self.speak_battle(
                        &e.driver1_name,
                        &e.driver2_name,
                        e.laps,
                        Self::plausible(e.pace_delta),
                    )
            }
            Deliver::FastestClass { e } => {
                let trigger = format!("fastest_lap_class:{}", e.class);
                self.cooldown(&trigger, 120.0) && {
                    let text = self.line(
                        "fastest_lap_class",
                        &[
                            Arg::Who(e.driver_name.clone()),
                            Arg::Lap(e.lap_time),
                            Arg::Text(e.class.clone()),
                        ],
                    );
                    self.fred(&trigger, text, None)
                }
            }
            Deliver::Fastest {
                e,
                trigger,
                routine,
            } => self.say_fastest(&e, &trigger, routine),
            Deliver::Retired { e } => self.say_retired(&e),
            Deliver::Collision {
                e,
                who,
                other,
                pos,
                crash,
                trigger,
            } => self.say_collision(&e, who, other, pos, crash, &trigger),
            Deliver::RaceUpdate => self.say_race_update(),
            Deliver::Timesheet => self.say_timesheet(),
            Deliver::PlayerPosition { at } => self.player_position_line(at),
            Deliver::PersonalBest { lap_time, previous } => {
                self.say_personal_best(lap_time, previous)
            }
            Deliver::RuleFiller => self.say_rule_filler(),
            Deliver::AiLine {
                persona,
                text,
                asked_at,
            } => self.say_ai_colour(&persona, &text, asked_at),
            Deliver::FlagYellow { trigger, double } => self.say_flag_yellow(&trigger, double),
            Deliver::FlagRed => {
                let text = self.line("flag_red", &[]);
                let ed = self.ed(0.8, "flag_red_ed", vec![]);
                if !self.fred("flag_red", text, ed) {
                    return false;
                }
                self.caution_said = true;
                true
            }
            Deliver::StoryRecovery {
                name,
                story,
                from,
                rank,
                recovered,
            } => self.say_story_recovery(&name, story, from, rank, recovered),
            Deliver::StoryStint { picked } => self.say_story_stint(&picked),
            Deliver::Phase { trigger, count } => self.say_phase(&trigger, count),
            Deliver::Call => self.say_call(),
            Deliver::PlayerCall => self.say_player_call(),
            Deliver::WeatherTalk {
                air,
                track,
                rain,
                rain_state,
            } => self.say_weather_talk(air, track, rain, rain_state),
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // The opening
    // ═══════════════════════════════════════════════════════════════

    fn speak_intro(&mut self, t: &TelemetryData, game_name: &str) {
        let mut field: Vec<_> = t
            .participants
            .iter()
            .filter(|p| p.is_active && !p.name.is_empty() && p.race_position > 0)
            .collect();
        field.sort_by_key(|p| p.race_position);
        let cars = field.len() as i32;
        // Without a list of the drivers, the number of cars the game gives where it shows the cars themselves too
        // (AC EVO, their positions): "10 laps, 10 cars". Not from a count alone (AC's static page).
        let cars_in_session = if cars >= 2 {
            cars
        } else if !t.other_cars.is_empty() {
            t.num_participants.max(t.other_cars.len() as i32 + 1)
        } else {
            0
        };
        let mut parts = vec![self.line(
            "intro_welcome",
            &[
                Arg::Text(self.track.clone()),
                Arg::Text(game_name.to_string()),
            ],
        )];
        // More than one class: say which (a field of LMDh, GT3 and GT4 is not "25 cars" racing each other).
        let mut classes: Vec<String> = Vec::new();
        for p in &field {
            if !p.car_class.is_empty() && !classes.contains(&p.car_class) {
                classes.push(p.car_class.clone());
            }
        }
        let (my_class, my_rank, multi) = Self::player_rank_of(t);
        self.player_class = my_class;
        self.player_class_multi = multi;
        if t.race_state == RaceState::NotStarted {
            self.player_grid_rank = my_rank;
        }
        let ed: Option<EdReply>;

        match self.session {
            SessionState::Race | SessionState::FormationLap => {
                let text = if cars_in_session >= 2 {
                    if self.laps_in_event > 0 {
                        self.line(
                            "intro_race_laps",
                            &[Arg::Int(self.laps_in_event), Arg::Int(cars_in_session)],
                        )
                    } else {
                        self.line("intro_race", &[Arg::Int(cars_in_session)])
                    }
                } else {
                    self.line("intro_race_plain", &[])
                };
                parts.push(text);
                if classes.len() >= 2 {
                    let list = self.list_of(&classes);
                    parts.push(self.line(
                        "intro_classes",
                        &[Arg::Int(classes.len() as i32), Arg::Text(list)],
                    ));
                }

                // On the grid the order is the starting grid.
                let on_grid = cars >= 2 && t.race_state == RaceState::NotStarted;
                let pole = if on_grid {
                    field[0].name.clone()
                } else {
                    String::new()
                };
                let second = if on_grid {
                    field[1].name.clone()
                } else {
                    String::new()
                };
                if on_grid && pole == self.player {
                    let text = self.line(
                        "intro_pole_player",
                        &[
                            self.me(),
                            Arg::Who(second),
                            Arg::Text(self.car_spoken.clone()),
                        ],
                    );
                    parts.push(text);
                    ed = self.ed(1.0, "race_intro_pole_ed", vec![self.me()]);
                } else if on_grid {
                    parts
                        .push(self.line("intro_pole", &[Arg::Who(pole.clone()), Arg::Who(second)]));
                    // A presenter opens with the front of the grid. The player's own slot belongs in the opening
                    // when he starts there (the first three); from the midfield he is one of the field.
                    if (1..=3).contains(&my_rank) {
                        let text = self.line(
                            "intro_player_grid",
                            &[
                                self.me(),
                                self.player_pos(my_rank),
                                Arg::Text(self.car_spoken.clone()),
                            ],
                        );
                        parts.push(text);
                        // "4 cars ahead of de Jong": in a multiclass race the cars of his own class.
                        ed = if t.position == 2 {
                            self.ed(
                                1.0,
                                "race_intro_front_row_ed",
                                vec![self.me(), Arg::Who(pole)],
                            )
                        } else if self.laps_in_event > 0 {
                            self.ed(
                                1.0,
                                "race_intro_ed",
                                vec![
                                    self.me(),
                                    Arg::Int(my_rank - 1),
                                    Arg::Int(self.laps_in_event),
                                ],
                            )
                        } else {
                            self.ed(
                                1.0,
                                "race_intro_nolaps_ed",
                                vec![self.me(), Arg::Int(my_rank - 1)],
                            )
                        };
                    } else {
                        ed = self.ed(0.8, "session_intro_ed", vec![]);
                    }
                } else {
                    // No grid to read (a rolling start, a game that calls the race started at once): with a field
                    // the race is the story; without one the player's car is all there is to introduce.
                    if cars < 2 {
                        parts.push(self.intro_player());
                    }
                    ed = self.ed(0.8, "session_intro_ed", vec![]);
                }
            }
            SessionState::Qualify => {
                parts.push(if cars_in_session >= 2 {
                    self.line("intro_qualify", &[Arg::Int(cars_in_session)])
                } else {
                    self.line("intro_qualify_plain", &[])
                });
                parts.push(self.intro_player());
                ed = self.ed(1.0, "qualify_intro_ed", vec![]);
            }
            SessionState::TimeAttack => {
                // Without a player name (Assetto Corsa Rally) not "Just the Subaru, the Subaru and the stopwatch"
                parts.push(if !self.player.is_empty() {
                    self.line(
                        "intro_timetrial",
                        &[self.me(), Arg::Text(self.car_spoken.clone())],
                    )
                } else {
                    self.line("intro_timetrial_car", &[Arg::Text(self.car_spoken.clone())])
                });
                ed = self.ed(0.8, "timetrial_intro_ed", vec![]);
            }
            _ => {
                parts.push(if cars_in_session >= 2 {
                    self.line("intro_practice", &[Arg::Int(cars_in_session)])
                } else {
                    self.line("intro_practice_plain", &[])
                });
                parts.push(self.intro_player());
                ed = self.ed(0.8, "practice_intro_ed", vec![]);
            }
        }

        if t.rain_density > 0.1 {
            parts.push(self.line("intro_rain", &[]));
        } else if t.track_temp > 40.0 {
            parts.push(self.line(
                "intro_hot",
                &[Arg::Int(super::text::round_even(t.track_temp) as i32)],
            ));
        } else if t.track_temp > 0.0 && t.track_temp < 15.0 {
            parts.push(self.line(
                "intro_cold",
                &[Arg::Int(super::text::round_even(t.track_temp) as i32)],
            ));
        }

        let text = self.join(&parts);
        self.fred("session_intro_full", text, ed);
    }

    /// Without a name (games without a list of drivers) the player is called after the car: then not the car twice.
    fn intro_player(&mut self) -> String {
        if !self.player.is_empty() {
            self.line(
                "intro_player",
                &[self.me(), Arg::Text(self.car_spoken.clone())],
            )
        } else {
            self.line("intro_car", &[Arg::Text(self.car_spoken.clone())])
        }
    }

    /// The opening of a race joined on screen: the circuit, then how the race stands now (the top three, the lap)
    /// or, on the grid, the grid; never a start or a "live" that was not. A moment, said as soon as the picture runs
    /// and the air is clear.
    ///
    /// The C# closure keeps the frame itself and reads its list of drivers when the line is said; here the names
    /// and classes of that frame are taken now.
    fn queue_watch_intro(&mut self, t: &TelemetryData, game_name: &str, live: bool) {
        let on_grid = t.race_state == RaceState::NotStarted;
        let mut field: Vec<_> = t
            .participants
            .iter()
            .filter(|p| p.is_active && !p.name.is_empty() && p.race_position > 0)
            .collect();
        field.sort_by_key(|p| p.race_position);
        let mut classes: Vec<String> = Vec::new();
        for p in &field {
            if !p.car_class.is_empty() && !classes.contains(&p.car_class) {
                classes.push(p.car_class.clone());
            }
        }
        self.add(
            "watch-intro",
            10,
            false,
            40.0,
            Deliver::WatchIntro {
                field: field.iter().map(|p| p.name.clone()).collect(),
                classes,
                game_name: game_name.to_string(),
                live,
                on_grid,
            },
            0.0,
            None,
        );
    }

    fn say_watch_intro(
        &mut self,
        field: &[String],
        classes: &[String],
        game_name: &str,
        live: bool,
        on_grid: bool,
    ) -> bool {
        // Who is where as the tracker sees it now (the snapshot is seconds old by the time the air is clear)
        let tracked = self.field();
        let order: Vec<String> = if tracked.len() >= field.len() && !tracked.is_empty() {
            tracked.iter().map(|d| d.name.clone()).collect()
        } else {
            field.to_vec()
        };
        let cars = field.len().max(tracked.len()) as i32;
        let mut parts = vec![if live {
            self.line(
                "intro_welcome",
                &[
                    Arg::Text(self.track.clone()),
                    Arg::Text(game_name.to_string()),
                ],
            )
        } else {
            self.line("replay_intro_welcome", &[Arg::Text(self.track.clone())])
        }];
        let racing = matches!(
            self.session,
            SessionState::Race | SessionState::FormationLap
        );
        if racing && on_grid && cars >= 2 {
            parts.push(if self.laps_in_event > 0 {
                self.line(
                    "intro_race_laps",
                    &[Arg::Int(self.laps_in_event), Arg::Int(cars)],
                )
            } else {
                self.line("intro_race", &[Arg::Int(cars)])
            });
            parts.push(self.line(
                "intro_pole",
                &[Arg::Who(order[0].clone()), Arg::Who(order[1].clone())],
            ));
        } else if racing && cars >= 3 {
            parts.push(self.line(
                "replay_intro_join",
                &[
                    Arg::Int(cars),
                    Arg::Who(order[0].clone()),
                    Arg::Who(order[1].clone()),
                    Arg::Who(order[2].clone()),
                ],
            ));
            let lap = self.leader_laps + 1;
            if self.laps_in_event > 1 && lap <= self.laps_in_event {
                parts.push(self.line(
                    "replay_intro_lap",
                    &[Arg::Int(lap), Arg::Int(self.laps_in_event)],
                ));
            }
        } else if racing {
            parts.push(self.line("intro_race_plain", &[]));
        } else if self.session == SessionState::Qualify {
            parts.push(if cars >= 2 {
                self.line("intro_qualify", &[Arg::Int(cars)])
            } else {
                self.line("intro_qualify_plain", &[])
            });
        } else if self.session == SessionState::TimeAttack {
        } else {
            parts.push(if cars >= 2 {
                self.line("intro_practice", &[Arg::Int(cars)])
            } else {
                self.line("intro_practice_plain", &[])
            });
        }
        if classes.len() >= 2 {
            let list = self.list_of(classes);
            parts.push(self.line(
                "intro_classes",
                &[Arg::Int(classes.len() as i32), Arg::Text(list)],
            ));
        }
        let text = self.join(&parts);
        if !self.fred("replay_intro", text, None) {
            return false;
        }
        self.watch_intro_said = true;
        true
    }

    /// "LMDh, GT3 and GT4".
    fn list_of(&self, items: &[String]) -> String {
        if items.len() == 1 {
            return items[0].clone();
        }
        let first = items[..items.len() - 1].join(", ");
        self.lines.text(
            "speech.work_and",
            &[
                PhraseValue::Text(first),
                PhraseValue::Text(items[items.len() - 1].clone()),
            ],
        )
    }
}

impl Deliver {
    /// `Fred(line, Line(line, args), Ed(...))`: the line said under its own name.
    pub(super) fn plain(
        line: &str,
        args: Vec<Late>,
        ed: Option<(f64, &str, Vec<Late>)>,
    ) -> Deliver {
        Deliver::Plain {
            say_as: line.to_string(),
            line: line.to_string(),
            args,
            corner: None,
            ed: ed.map(|(chance, trigger, args)| (chance, trigger.to_string(), args)),
        }
    }

    /// As [`plain`](Self::plain), with "at Turn 5" in the first sentence.
    pub(super) fn plain_at(
        line: &str,
        args: Vec<Late>,
        corner: f32,
        ed: Option<(f64, &str, Vec<Late>)>,
    ) -> Deliver {
        match Self::plain(line, args, ed) {
            Deliver::Plain {
                say_as,
                line,
                args,
                ed,
                ..
            } => Deliver::Plain {
                say_as,
                line,
                args,
                corner: Some(corner),
                ed,
            },
            other => other,
        }
    }
}
