//! Port of `Coaching/RaceAwareness.cs`.

use std::collections::HashMap;

use crate::models::{
    CrashDamageState, FlagColour, PitMode, PitSchedule, RacePenalty, RaceState, TelemetryData, YellowFlagState,
};

use super::coach_messages::CoachArg;
use super::text::fixed;
use super::track_surface::TrackSurface;

/// A line to say: who, which trigger (with "_at" when `corner` is known), urgent or not, and the numbers in it ({0},
/// {1}) for a line without a corner.
#[derive(Debug, Clone, PartialEq)]
pub struct AwarenessCall {
    pub coach: &'static str,
    pub trigger: &'static str,
    pub corner: Option<String>,
    pub urgent: bool,
    pub why: String,
    pub args: Option<Vec<CoachArg>>,
}

impl AwarenessCall {
    fn new(coach: &'static str, trigger: &'static str, corner: Option<String>, urgent: bool, why: impl Into<String>) -> Self {
        AwarenessCall { coach, trigger, corner, urgent, why: why.into(), args: None }
    }
}

/// What the coaches must not miss on track: the flags the game shows the player, race control (full-course yellow,
/// penalties, track-limit warnings) and the player's own offs and spins.
///
/// In the race at Monza on 2 October the player went off seven times (2-7 s on the grass, twice spinning), got the
/// track limits warning twice at the first chicane and drove through five double yellows; nobody said a word about
/// any of it. Jack answered the places lost with "Kop op" and once "Schud het van je af", Fred called the player "the
/// car in P15". Fred's flag lines are commentary about the field; this is the radio to the driver:
///  - Carlo, the engineer on the pit wall, calls the flags, race control and penalties (as a real engineer does).
///  - Jack, the driving coach, speaks about the player's own offs and spins, with the corner, and when it keeps
///    happening in the same corner.
///
/// Pure logic, fed one frame at a time (live or replayed from the database: tools/awareness-sim). The caller speaks
/// the calls; urgent ones go before everything else and may not wait long (a flag that sounds 10 s late is wrong).
#[derive(Debug, Clone)]
pub struct RaceAwareness {
    /// The drift HUD: sideways is the point, only the game's own "spinning" counts.
    pub drift_car: bool,

    last_call: HashMap<&'static str, f64>,

    // flags
    shown: FlagColour,
    candidate: FlagColour,
    candidate_since: f64,
    caution_called_at: f64,
    yellow_seen_at: f64,
    fcy: YellowFlagState,
    fcy_pits_open_said: bool,
    schedule: PitSchedule,

    // race control as RaceRoom counts it
    track_limit_warnings: i32,
    yellow_places: i32,
    open_penalty: RacePenalty,
    incident_step: i32,

    // offs
    off_since: Option<f64>,
    back_on_since: Option<f64>,
    off_distance: f32,
    off_spun: bool,
    off_said: bool,
    /// The spin or rejoin warning was said for this incident (or the one it continues).
    urgent_said: bool,
    last_incident_urgent: bool,
    last_incident_end: f64,
    stopped_since: Option<f64>,
    offs_per_corner: HashMap<String, i32>,
    repeat_said_lap: HashMap<String, i32>,
}

impl Default for RaceAwareness {
    fn default() -> Self {
        Self::new()
    }
}

impl RaceAwareness {
    /// Who spots and calls the flags: Carlo's job until 18 October 2026, then Max's, Jack's when Max went (23
    /// October), and Carlo's again since 30 October ("ask Carlo to be your spotter", one switch).
    pub const SPOTTER_VOICE: &'static str = "Carlo";

    /// A flag must show this long before it is called: AMS2 flips through slow car, none and double yellow in a frame.
    pub const FLAG_SETTLE_SECONDS: f64 = 0.4;
    /// Off the track this long while slow ([`SLOW_SPEED`](Self::SLOW_SPEED)): tell the driver to rejoin with care.
    pub const REJOIN_WARN_SECONDS: f64 = 1.0;
    /// Back on the track this long ends an off.
    pub const BACK_ON_SECONDS: f64 = 1.0;
    /// An off shorter than this (wheels on the grass for a moment) is not called.
    pub const MIN_OFF_SECONDS: f64 = 0.5;
    /// m/s, 80 km/h.
    pub const SLOW_SPEED: f32 = 22.0;
    /// A yellow within this long after the player's own off or spin is for the player: not called as a flag.
    pub const OWN_INCIDENT_SECONDS: f64 = 10.0;
    /// An off that starts this soon after the last one ended is the same incident: Jack does not speak twice.
    pub const SAME_INCIDENT_SECONDS: f64 = 8.0;

    /// Slip angle from which "spinning" is believed.
    pub const SPIN_SLIP_DEG: f32 = 60.0;
    /// A spin from the slip alone (the game silent) needs this speed (m/s, 22 km/h): slower, a few centimetres a frame
    /// are any angle.
    pub const SLIP_SPIN_SPEED: f32 = 6.0;

    /// The player stopped on the track (not in the pits, not on the grid, not after the flag) is an incident of his
    /// own at once: the game can show the yellow the moment he stands. Slower than this (m/s, 14 km/h; a kart in a
    /// hairpin is faster).
    pub const STOPPED_SPEED: f32 = 4.0;

    /// A black and white flag this soon after a yellow is the warning for passing under yellow.
    const YELLOW_WARNING_SECONDS: f64 = 15.0;

    pub fn new() -> Self {
        RaceAwareness {
            drift_car: false,
            last_call: HashMap::new(),
            shown: FlagColour::None,
            candidate: FlagColour::None,
            candidate_since: 0.0,
            caution_called_at: f64::NEG_INFINITY,
            yellow_seen_at: f64::NEG_INFINITY,
            fcy: YellowFlagState::NoFlag,
            fcy_pits_open_said: false,
            schedule: PitSchedule::None,
            track_limit_warnings: -1,
            yellow_places: 0,
            open_penalty: RacePenalty::None,
            incident_step: 0,
            off_since: None,
            back_on_since: None,
            off_distance: 0.0,
            off_spun: false,
            off_said: false,
            urgent_said: false,
            last_incident_urgent: false,
            last_incident_end: f64::NEG_INFINITY,
            stopped_since: None,
            offs_per_corner: HashMap::new(),
            repeat_said_lap: HashMap::new(),
        }
    }

    /// A flag call of the spotter's (aw_flag_*, aw_fcy*): the spotter switch decides whether it is said. The black
    /// flag, the meatball and the pit lane under a full-course yellow are Carlo's race-engineer calls and come without
    /// it.
    pub fn is_spotter_flag(trigger: &str) -> bool {
        (trigger.starts_with("aw_flag_") || trigger.starts_with("aw_fcy"))
            && !matches!(trigger, "aw_flag_black" | "aw_flag_meatball" | "aw_fcy_pits_closed" | "aw_fcy_pits_open")
    }

    /// A new session: nothing carried over.
    pub fn reset(&mut self) {
        self.last_call.clear();
        self.shown = FlagColour::None;
        self.candidate = FlagColour::None;
        self.caution_called_at = f64::NEG_INFINITY;
        self.yellow_seen_at = f64::NEG_INFINITY;
        self.fcy = YellowFlagState::NoFlag;
        self.fcy_pits_open_said = false;
        self.schedule = PitSchedule::None;
        self.track_limit_warnings = -1;
        self.yellow_places = 0;
        self.open_penalty = RacePenalty::None;
        self.incident_step = 0;
        self.end_off();
        self.last_incident_end = f64::NEG_INFINITY;
        self.last_incident_urgent = false;
        self.stopped_since = None;
        self.offs_per_corner.clear();
        self.repeat_said_lap.clear();
    }

    /// One frame of the player's own driving (not a replay, not another car on screen). `now` in seconds (any clock
    /// that runs with the game); `corner_at` names the corner at a lap distance, or `None`. `race`: offs and spins are
    /// only called in a race; in practice Jack's corner coach already does that after the corner.
    pub fn update(
        &mut self,
        t: &TelemetryData,
        now: f64,
        corner_at: &dyn Fn(f32) -> Option<String>,
        race: bool,
    ) -> Vec<AwarenessCall> {
        let mut calls = Vec::new();
        let in_pit = t.pit_mode != PitMode::None;
        // Offs are followed in every session: a yellow for the player's own off is not one to warn him about (9 Oct
        // 2026, Hockenheim practice: stopped in the gravel twice, and Carlo said "Yellow, yellow. Careful, no
        // passing"). Jack only calls them in a race; in practice the corner coach speaks about them.
        // Fred hears of the player's offs and spins in every session (Coach "Fred": the commentary names him like any
        // driver)
        if !in_pit {
            self.watch_off(t, now, corner_at, race, &mut calls);
        } else if self.off_since.is_some() {
            self.end_off();
        }
        self.watch_flags(t, now, corner_at, &mut calls);
        self.watch_race_control(t, &mut calls, now, corner_at);
        calls
    }

    // ── the player's offs and spins (Jack) ──────────────────────────────────

    /// Off the track: two or three wheels on grass or gravel (AMS2's surface per wheel), three tyres out (AC), or the
    /// game's own off-track state when the wheels agree. AMS2 also sets that state with all four wheels on the track:
    /// at Speedland's turn 8 (kart, 9 October) for a second every lap on its painted concrete, without a warning or
    /// penalty from the game, and Jack said "off at Turn 8" ten times in one race. So it only counts with two wheels
    /// on grass or gravel, or when the game does not report the surface.
    pub fn is_off(t: &TelemetryData) -> bool {
        TrackSurface::is_off(&t.terrain)
            || t.tyres_out >= 3
            || (t.crash_state == CrashDamageState::Offtrack as u32
                && matches!(TrackSurface::no_grip_wheels(&t.terrain), -1 | 2..))
    }

    /// The game says spinning or rolling, and the car really is: at least `SPIN_SLIP_DEG` off its direction of travel,
    /// or going backwards. AMS2 also says "spinning" for a kart going round a hairpin at 20-25 km/h only 2-14° off (8
    /// October, career in rental karts: seven "spins" in one race that were none).
    pub fn is_spinning(t: &TelemetryData) -> bool {
        Self::is_spinning_with(t, true)
    }

    /// `slip_alone`: also a spin when the game does not say so but the car is well sideways or going backwards. AMS2
    /// often leaves the crash state at none: Sebring, 18 October, the player spun twice on the run-off at turn 16
    /// (sideways at 60-70°, then backwards at 20 km/h) with crash state 0 on every frame. The game showed the yellow
    /// for it, and Carlo called "Yellow, yellow. Careful, no passing" about the player's own spin while Jack and Fred
    /// said nothing. Off for a drift car, where 60° is the point.
    pub fn is_spinning_with(t: &TelemetryData, slip_alone: bool) -> bool {
        if t.crash_state == CrashDamageState::Rolling as u32 {
            return true;
        }
        let game_says = t.crash_state == CrashDamageState::Spinning as u32;
        if !game_says && !slip_alone {
            return false;
        }
        // (the C# trusts the game when it gives no velocity at all; here the velocity is always there, and all zero
        // comes to the same answer)
        let v = t.local_velocity;
        let (forward, sideways) = (-v[2], v[0]); // every reader: +z is backwards, +x is left
        let speed2 = forward * forward + sideways * sideways;
        if game_says {
            if speed2 < 1.0 {
                return true; // standing still: nothing to measure
            }
            if forward < 0.0 {
                return true; // going backwards
            }
            return slip_deg(forward, sideways) >= Self::SPIN_SLIP_DEG;
        }
        // On its own the slip must be clear: at speed, and backwards only when not reversing on purpose
        if speed2 < Self::SLIP_SPIN_SPEED * Self::SLIP_SPIN_SPEED {
            return false;
        }
        if forward < 0.0 {
            return t.gear >= 0 && -forward >= Self::SLIP_SPIN_SPEED / 2.0;
        }
        slip_deg(forward, sideways) >= Self::SPIN_SLIP_DEG
    }

    /// `race` false: Jack's lines are not said (the C# hands them a list nobody reads); Fred's always are.
    fn watch_off(
        &mut self,
        t: &TelemetryData,
        now: f64,
        corner_at: &dyn Fn(f32) -> Option<String>,
        race: bool,
        calls: &mut Vec<AwarenessCall>,
    ) {
        let spin = Self::is_spinning_with(t, !self.drift_car);
        self.watch_stopped(t, now);
        let off = spin || Self::is_off(t);
        if off {
            self.back_on_since = None;
            if self.off_since.is_none() {
                self.off_since = Some(now);
                self.off_distance = t.lap_distance;
                self.off_spun = false;
                // Back off within seconds of the last one (a spin, then sliding onto the grass): the same incident,
                // already said. The spin or rejoin warning still comes if only the small line was said: Daytona, 26
                // September, wheels in the grass at turn 4 at 244 km/h, then 3 s later off at West Horseshoe down to 5
                // km/h, without a word.
                let same = now - self.last_incident_end < Self::SAME_INCIDENT_SECONDS;
                self.off_said = same;
                self.urgent_said = same && self.last_incident_urgent;
            }
            let off_since = self.off_since.unwrap_or(now);
            if spin {
                self.off_spun = true;
            }
            if !self.urgent_said && self.off_spun {
                self.off_said = true;
                self.urgent_said = true;
                let jack = AwarenessCall::new("Jack", "aw_spin", corner_at(self.off_distance), true, "spin");
                if race {
                    calls.push(jack);
                }
                calls.push(AwarenessCall::new(
                    "Fred",
                    "spin",
                    None,
                    false,
                    format!("player spin at {} m", fixed(self.off_distance as f64, 0)),
                ));
            } else if !self.urgent_said && now - off_since >= Self::REJOIN_WARN_SECONDS && t.speed < Self::SLOW_SPEED {
                self.off_said = true;
                self.urgent_said = true;
                let jack = AwarenessCall::new(
                    "Jack",
                    "aw_off_rejoin",
                    corner_at(self.off_distance),
                    true,
                    format!("off {} s, slow", fixed(now - off_since, 1)),
                );
                if race {
                    calls.push(jack);
                }
                calls.push(AwarenessCall::new(
                    "Fred",
                    "off_slow",
                    None,
                    false,
                    format!("player off and slow at {} m", fixed(self.off_distance as f64, 0)),
                ));
            }
            return;
        }
        let Some(off_since) = self.off_since else { return };
        let back_on_since = *self.back_on_since.get_or_insert(now);
        if now - back_on_since < Self::BACK_ON_SECONDS {
            return;
        }

        let length = back_on_since - off_since;
        let corner = corner_at(self.off_distance);
        if length >= Self::MIN_OFF_SECONDS {
            // One line per off (replay of the Donington race, 8 October: "off at McLeans", "McLeans again" and the
            // corner coach's "caught you out twice" within ten seconds). A repeat replaces the short-off line; after a
            // rejoin or spin line it is not said at all (the corner coach adds the cause once the corner is measured).
            let mut repeat = false;
            if let Some(corner) = &corner {
                let count = {
                    let c = self.offs_per_corner.entry(corner.clone()).or_insert(0);
                    *c += 1;
                    *c
                };
                let lap = t.laps_completed;
                if count >= 2 && self.repeat_said_lap.get(corner).is_none_or(|&said| lap - said >= 3) {
                    self.repeat_said_lap.insert(corner.clone(), lap);
                    repeat = true;
                    if !self.off_said && race {
                        calls.push(AwarenessCall::new(
                            "Jack",
                            "aw_off_repeat",
                            Some(corner.clone()),
                            false,
                            format!("off number {count} at {corner}"),
                        ));
                    }
                }
            }
            // A short off is no danger: once in 90 s. With 30 s another player heard five in five minutes (Cadwell
            // Park race, replayed 23 Oct), "Two wheels off. Keep it tidy." twice in 40 s among them.
            if !repeat && !self.off_said && self.cooldown("aw_off_short", now, 90.0) && race {
                calls.push(AwarenessCall::new(
                    "Jack",
                    "aw_off_short",
                    corner.clone(),
                    false,
                    format!("off {} s at speed", fixed(length, 1)),
                ));
            }
            // Fred: the player off like any other driver (with the place it began)
            if !self.off_said {
                calls.push(AwarenessCall::new(
                    "Fred",
                    "off",
                    None,
                    false,
                    format!("player off {} s at {} m", fixed(length, 1), fixed(self.off_distance as f64, 0)),
                ));
            }
            self.last_incident_end = now;
            self.last_incident_urgent = self.urgent_said;
        }
        self.end_off();
    }

    fn end_off(&mut self) {
        self.off_since = None;
        self.back_on_since = None;
        self.off_spun = false;
        self.off_said = false;
        self.urgent_said = false;
    }

    fn own_incident(&self, now: f64) -> bool {
        self.off_since.is_some() || self.stopped_since.is_some() || now - self.last_incident_end < Self::OWN_INCIDENT_SECONDS
    }

    /// The player's own incident is going on or just over: a yellow now is for him (also for the corner coach: not a
    /// "yellow, not counted" corner).
    pub fn own_incident_now(&self, now: f64) -> bool {
        self.own_incident(now)
    }

    /// Stopped on the track in a running session (a spin the game did not see, stalled, stuck against a wall): his own
    /// incident, not a flag for someone else.
    fn watch_stopped(&mut self, t: &TelemetryData, now: f64) {
        let stopped = t.speed < Self::STOPPED_SPEED && t.race_state == RaceState::Racing && t.is_racing();
        if !stopped {
            if self.stopped_since.is_some() {
                self.last_incident_end = now;
            }
            self.stopped_since = None;
            return;
        }
        self.stopped_since.get_or_insert(now);
    }

    // ── flags (Carlo) ───────────────────────────────────────────────────────

    fn watch_flags(
        &mut self,
        t: &TelemetryData,
        now: f64,
        corner_at: &dyn Fn(f32) -> Option<String>,
        calls: &mut Vec<AwarenessCall>,
    ) {
        let flag = t.highest_flag;
        if matches!(flag, FlagColour::Yellow | FlagColour::DoubleYellow) {
            self.yellow_seen_at = now;
        }
        if flag != self.candidate {
            self.candidate = flag;
            self.candidate_since = now;
        }
        if self.candidate == self.shown || now - self.candidate_since < Self::FLAG_SETTLE_SECONDS {
            return;
        }

        self.shown = self.candidate;
        let fcy = !matches!(self.fcy, YellowFlagState::NoFlag | YellowFlagState::Invalid);
        let spotter = Self::SPOTTER_VOICE;
        let shown = self.shown;
        match shown {
            // RaceRoom says when the player caused the yellow himself, and where the incident is: then the corner is
            // named ("Yellow flag at Tarzan"; 28 October 2026)
            FlagColour::Yellow | FlagColour::DoubleYellow
                if !fcy && !self.own_incident(now) && !t.yellow_caused_by_player =>
            {
                let trigger =
                    if shown == FlagColour::DoubleYellow { "aw_flag_double_yellow" } else { "aw_flag_yellow" };
                let at = t.yellow_at_lap_distance;
                let corner = if at >= 0.0 && (t.track_length <= 0.0 || at <= t.track_length) { corner_at(at) } else { None };
                if self.cooldown("aw_flag_caution", now, 20.0) {
                    let place = if at >= 0.0 {
                        format!(
                            ", incident at {} m, player at {} m",
                            fixed(at as f64, 0),
                            fixed(t.lap_distance as f64, 0)
                        )
                    } else {
                        String::new()
                    };
                    calls.push(AwarenessCall::new(
                        spotter,
                        trigger,
                        corner,
                        true,
                        format!("{:?} ({:?}){}", self.shown, t.flag_reason, place),
                    ));
                    self.caution_called_at = now;
                }
            }
            // Green after a called yellow, also with a moment of no flag in between (AMS2 shows none when the zone
            // ends)
            FlagColour::Green if now - self.caution_called_at < 120.0 => {
                self.caution_called_at = f64::NEG_INFINITY;
                calls.push(AwarenessCall::new(spotter, "aw_flag_green", None, false, "green after the yellow"));
            }
            FlagColour::Blue if self.cooldown("aw_flag_blue", now, 60.0) => {
                calls.push(AwarenessCall::new(spotter, "aw_flag_blue", None, true, "blue"));
            }
            // Two minutes apart: in a kart race (40 s laps, a slow kart every lap) it came 14 times in an hour (8
            // October).
            FlagColour::WhiteSlowCar if !self.own_incident(now) && self.cooldown("aw_flag_slow_car", now, 120.0) => {
                calls.push(AwarenessCall::new(spotter, "aw_flag_slow_car", None, true, "slow car"));
            }
            // AMS2 does not say why it shows the black and white flag. Right after a yellow it is the warning for
            // passing under it (Speedland, 9 October: two "track limits" calls that each came after places gained
            // under double yellow and given back); the corner where the flag appears is then not where anything
            // happened either.
            FlagColour::BlackAndWhite
                if now - self.yellow_seen_at < Self::YELLOW_WARNING_SECONDS
                    && self.cooldown("aw_track_limits", now, 15.0) =>
            {
                calls.push(AwarenessCall::new(
                    "Carlo",
                    "aw_warning_yellow",
                    None,
                    true,
                    "black-white flag after a yellow: passing under yellow",
                ));
            }
            FlagColour::BlackAndWhite if self.cooldown("aw_track_limits", now, 15.0) => {
                calls.push(AwarenessCall::new(
                    "Carlo",
                    "aw_track_limits",
                    corner_at(t.lap_distance),
                    true,
                    "black-white flag: track limits",
                ));
            }
            FlagColour::Black if self.cooldown("aw_flag_black", now, 60.0) => {
                calls.push(AwarenessCall::new("Carlo", "aw_flag_black", None, true, "black"));
            }
            FlagColour::BlackOrangeCircle if self.cooldown("aw_flag_meatball", now, 60.0) => {
                calls.push(AwarenessCall::new("Carlo", "aw_flag_meatball", None, true, "black with orange circle"));
            }
            FlagColour::Red if self.cooldown("aw_flag_red", now, 60.0) => {
                calls.push(AwarenessCall::new(spotter, "aw_flag_red", None, true, "red"));
            }
            _ => {}
        }
    }

    // ── race control: full-course yellow and penalties (Carlo) ──────────────

    fn watch_race_control(
        &mut self,
        t: &TelemetryData,
        calls: &mut Vec<AwarenessCall>,
        now: f64,
        corner_at: &dyn Fn(f32) -> Option<String>,
    ) {
        self.watch_race_room_control(t, calls, now, corner_at);

        let fcy = t.yellow_flag_state;
        let spotter = Self::SPOTTER_VOICE;
        if fcy != self.fcy {
            let before = self.fcy;
            self.fcy = fcy;
            match fcy {
                YellowFlagState::Pending if matches!(before, YellowFlagState::NoFlag | YellowFlagState::Invalid) => {
                    self.fcy_pits_open_said = false;
                    calls.push(AwarenessCall::new(spotter, "aw_fcy", None, true, "full-course yellow"));
                }
                YellowFlagState::PitsClosed => {
                    calls.push(AwarenessCall::new("Carlo", "aw_fcy_pits_closed", None, false, "pits closed"));
                }
                YellowFlagState::PitLeadLap | YellowFlagState::PitsOpen | YellowFlagState::PitsOpen2
                    if !self.fcy_pits_open_said =>
                {
                    self.fcy_pits_open_said = true;
                    calls.push(AwarenessCall::new(
                        "Carlo",
                        "aw_fcy_pits_open",
                        None,
                        false,
                        format!("pits open ({fcy:?})"),
                    ));
                }
                YellowFlagState::LastLap => {
                    calls.push(AwarenessCall::new(spotter, "aw_fcy_last_lap", None, true, "last lap under yellow"));
                }
                YellowFlagState::Resume => {
                    calls.push(AwarenessCall::new(spotter, "aw_fcy_resume", None, true, "green, restart"));
                }
                YellowFlagState::RaceHalt if self.cooldown("aw_flag_red", now, 60.0) => {
                    calls.push(AwarenessCall::new(spotter, "aw_flag_red", None, true, "race halted"));
                }
                _ => {}
            }
        }

        let schedule = t.pit_schedule;
        if schedule != self.schedule {
            self.schedule = schedule;
            // With the reason where the game gives it (28 Oct 2026, RaceRoom Imola: a drive-through after the
            // mandatory stop, and nobody said what for; the pit lane entry was at 91 km/h)
            if schedule == PitSchedule::DriveThrough {
                let trigger = match t.penalty_reason {
                    1 => "aw_penalty_dt_cut",
                    2 => "aw_penalty_dt_speeding",
                    3 => "aw_penalty_dt_false_start",
                    4 => "aw_penalty_dt_blue",
                    _ => "aw_penalty_drive_through",
                };
                calls.push(AwarenessCall::new(
                    "Carlo",
                    trigger,
                    None,
                    true,
                    format!("drive-through (reason {})", t.penalty_reason),
                ));
            } else if schedule == PitSchedule::StopGo {
                let trigger = match t.penalty_reason {
                    1 | 2 => "aw_penalty_sg_cut",
                    3 => "aw_penalty_sg_yellow",
                    _ => "aw_penalty_stop_go",
                };
                calls.push(AwarenessCall::new(
                    "Carlo",
                    trigger,
                    None,
                    true,
                    format!("stop-go (reason {})", t.penalty_reason),
                ));
            }
        }
    }

    /// Race control where the game counts it itself (RaceRoom, 28 October 2026; AMS2 only shows a black and white
    /// flag, see `watch_flags`): a new track-limit warning with the corner, places gained under a yellow to give back,
    /// a slow-down or time penalty, and the incident points at half and three quarters of the server's maximum.
    fn watch_race_room_control(
        &mut self,
        t: &TelemetryData,
        calls: &mut Vec<AwarenessCall>,
        now: f64,
        corner_at: &dyn Fn(f32) -> Option<String>,
    ) {
        if t.track_limit_warnings >= 0 {
            if self.track_limit_warnings >= 0
                && t.track_limit_warnings > self.track_limit_warnings
                && self.cooldown("aw_track_limits", now, 15.0)
            {
                calls.push(AwarenessCall::new(
                    "Carlo",
                    "aw_track_limits",
                    corner_at(t.lap_distance),
                    true,
                    format!("track limits warning {}", t.track_limit_warnings),
                ));
            }
            self.track_limit_warnings = t.track_limit_warnings;
        }

        if t.yellow_places_gained > self.yellow_places && self.cooldown("aw_yellow_give_back", now, 20.0) {
            calls.push(AwarenessCall::new(
                "Carlo",
                "aw_yellow_give_back",
                None,
                true,
                format!("{} place(s) gained under yellow", t.yellow_places_gained),
            ));
        }
        self.yellow_places = t.yellow_places_gained;

        if t.open_penalty != self.open_penalty {
            self.open_penalty = t.open_penalty;
            if t.open_penalty == RacePenalty::SlowDown {
                calls.push(AwarenessCall::new("Carlo", "aw_penalty_slow_down", None, true, "slow-down penalty"));
            } else if t.open_penalty == RacePenalty::Time {
                calls.push(AwarenessCall::new("Carlo", "aw_penalty_time", None, false, "time penalty"));
            }
        }

        if t.max_incident_points > 0 && t.incident_points >= 0 {
            let step = if t.incident_points * 4 >= t.max_incident_points * 3 {
                2
            } else if t.incident_points * 2 >= t.max_incident_points {
                1
            } else {
                0
            };
            if step > self.incident_step {
                calls.push(AwarenessCall {
                    args: Some(vec![CoachArg::from(t.incident_points), CoachArg::from(t.max_incident_points)]),
                    ..AwarenessCall::new(
                        "Carlo",
                        "aw_incident_points",
                        None,
                        false,
                        format!("{} of {} incident points", t.incident_points, t.max_incident_points),
                    )
                });
            }
            self.incident_step = self.incident_step.max(step);
        }
    }

    fn cooldown(&mut self, key: &'static str, now: f64, seconds: f64) -> bool {
        if let Some(&last) = self.last_call.get(key) {
            if now - last < seconds {
                return false;
            }
        }
        self.last_call.insert(key, now);
        true
    }
}

fn slip_deg(forward: f32, sideways: f32) -> f32 {
    sideways.atan2(forward).abs() * 180.0 / std::f32::consts::PI
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{GameState, SessionState};

    // The scenarios of tools/loc-test ("Sebring 18 October", "Night 21 October: incidents", "RaceRoom 28 October"),
    // with what it checks. Frames at 20 Hz on a clock that adds 0.05 s, as the C# loops do.

    /// Feeds frames until the clock reaches `until`.
    struct Drive {
        aw: RaceAwareness,
        now: f64,
        got: Vec<AwarenessCall>,
    }

    impl Drive {
        fn new() -> Self {
            Drive { aw: RaceAwareness::new(), now: 0.0, got: Vec::new() }
        }

        fn run(&mut self, until: f64, corner_at: &dyn Fn(f32) -> Option<String>, race: bool, mut frame: impl FnMut() -> TelemetryData) {
            for _ in 0..100_000 {
                if self.now >= until {
                    break;
                }
                let calls = self.aw.update(&frame(), self.now, corner_at, race);
                self.got.extend(calls);
                self.now += 0.05;
            }
        }

        fn said(&self) -> Vec<String> {
            self.got.iter().map(|c| format!("{} {}", c.coach, c.trigger)).collect()
        }
    }

    fn nowhere(_: f32) -> Option<String> {
        None
    }

    /// The player's own car at a speed and a slip angle (AMS2 axes: +z backwards, +x left).
    fn own(speed: f32, slip_deg: f32, flag: FlagColour, gear: i32) -> TelemetryData {
        let rad = slip_deg * std::f32::consts::PI / 180.0;
        TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            speed,
            gear,
            highest_flag: flag,
            lap_distance: 4300.0,
            local_velocity: [speed * rad.sin(), 0.0, -speed * rad.cos()],
            ..Default::default()
        }
    }

    #[test]
    fn a_spin_of_your_own_is_found_from_the_slip_and_its_yellow_is_not_called() {
        let mut d = Drive::new();
        d.run(5.0, &nowhere, true, || own(50.0, 2.0, FlagColour::None, 3));
        // sideways at 70° for a second (the game says nothing), then backwards, then the game shows the yellow while
        // he stands
        d.run(6.0, &nowhere, true, || own(20.0, 70.0, FlagColour::None, 3));
        d.run(7.0, &nowhere, true, || own(6.0, 175.0, FlagColour::None, 3));
        d.run(12.0, &nowhere, true, || own(1.0, 0.0, FlagColour::Yellow, 3));
        d.run(20.0, &nowhere, true, || own(40.0, 2.0, FlagColour::None, 3));
        assert_eq!(d.said(), ["Jack aw_spin", "Fred spin"]);
        assert!(d.got[0].urgent && !d.got[1].urgent);
        assert_eq!((d.got[0].why.as_str(), d.got[1].why.as_str()), ("spin", "player spin at 4300 m"));

        // Long after: a yellow for someone else is the spotter's, and the green after it
        d.got.clear();
        d.run(40.0, &nowhere, true, || own(50.0, 2.0, FlagColour::None, 3));
        d.run(45.0, &nowhere, true, || own(50.0, 2.0, FlagColour::DoubleYellow, 3));
        d.run(50.0, &nowhere, true, || own(50.0, 2.0, FlagColour::Green, 3));
        assert_eq!(d.said(), ["Carlo aw_flag_double_yellow", "Carlo aw_flag_green"]);
        assert_eq!(d.got[0].why, "DoubleYellow (None)");
        assert!(d.got[0].urgent && !d.got[1].urgent);

        // Stopped on the track (stalled, stuck): a yellow then is his own too
        let mut stop = Drive::new();
        stop.run(5.0, &nowhere, true, || own(50.0, 0.0, FlagColour::None, 3));
        assert!(!stop.aw.own_incident_now(stop.now));
        stop.run(8.0, &nowhere, true, || own(0.5, 0.0, FlagColour::Yellow, 3));
        assert!(!stop.got.iter().any(|c| c.trigger.starts_with("aw_flag")), "{:?}", stop.said());
        assert!(stop.aw.own_incident_now(stop.now));

        // Not a spin: a drift car at 70°, reversing on purpose, a slow kart in a hairpin
        let mut drift = Drive::new();
        drift.aw.drift_car = true;
        drift.run(3.0, &nowhere, true, || own(20.0, 70.0, FlagColour::None, 3));
        assert!(!drift.got.iter().any(|c| c.trigger == "aw_spin"));
        assert!(!RaceAwareness::is_spinning(&own(4.0, 180.0, FlagColour::None, -1)));
        assert!(!RaceAwareness::is_spinning(&own(4.0, 70.0, FlagColour::None, 3)));
    }

    #[test]
    fn what_the_game_says_about_a_spin_is_checked_against_the_car() {
        let with_state = |state: CrashDamageState, speed: f32, slip: f32| TelemetryData {
            crash_state: state as u32,
            ..own(speed, slip, FlagColour::None, 3)
        };
        // AMS2 says "spinning" for a kart going round a hairpin only a few degrees off
        assert!(!RaceAwareness::is_spinning(&with_state(CrashDamageState::Spinning, 6.5, 10.0)));
        assert!(RaceAwareness::is_spinning(&with_state(CrashDamageState::Spinning, 6.5, 65.0)));
        assert!(RaceAwareness::is_spinning(&with_state(CrashDamageState::Spinning, 3.0, 170.0)));
        assert!(RaceAwareness::is_spinning(&with_state(CrashDamageState::Spinning, 0.5, 0.0)));
        assert!(RaceAwareness::is_spinning(&with_state(CrashDamageState::Rolling, 30.0, 0.0)));
        // the slip alone: at speed only; and not at all when the caller says so (the drift HUD)
        assert!(RaceAwareness::is_spinning(&own(20.0, 70.0, FlagColour::None, 3)));
        assert!(!RaceAwareness::is_spinning_with(&own(20.0, 70.0, FlagColour::None, 3), false));
        assert!(RaceAwareness::is_spinning_with(&with_state(CrashDamageState::Spinning, 20.0, 70.0), false));
        assert!(RaceAwareness::is_spinning(&own(8.0, 180.0, FlagColour::None, 2)));

        // Off: the wheels on the grass, three tyres out (AC), or the game's state when the wheels agree
        let on = |terrain: [u32; 4], state: CrashDamageState, tyres_out: i32| TelemetryData {
            terrain,
            crash_state: state as u32,
            tyres_out,
            ..Default::default()
        };
        assert!(RaceAwareness::is_off(&on([7, 7, 7, 0], CrashDamageState::None, -1)));
        assert!(!RaceAwareness::is_off(&on([7, 0, 7, 0], CrashDamageState::None, -1)));
        assert!(RaceAwareness::is_off(&on([7, 0, 7, 0], CrashDamageState::Offtrack, -1)));
        assert!(!RaceAwareness::is_off(&on([0, 0, 0, 0], CrashDamageState::Offtrack, -1)), "Speedland's painted concrete");
        assert!(RaceAwareness::is_off(&on([0, 0, 0, 0], CrashDamageState::None, 3)));
    }

    fn daytona(speed: f32, d: f32, grass: bool, slip_deg: f32) -> TelemetryData {
        let rad = slip_deg * std::f32::consts::PI / 180.0;
        TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            speed,
            gear: 4,
            lap_distance: d,
            terrain: if grass { [7; 4] } else { [0; 4] },
            local_velocity: [speed * rad.sin(), 0.0, -speed * rad.cos()],
            ..Default::default()
        }
    }

    fn daytona_corner(d: f32) -> Option<String> {
        Some(if d < 1650.0 { "Turn 4" } else { "West Horseshoe" }.to_string())
    }

    /// Drives the plan (until, speed, on the grass, slip) from 1400 m on; `race` false is a practice session.
    fn daytona_drive(plan: &[(f64, f32, bool, f32)], race: bool) -> Vec<AwarenessCall> {
        let mut d = Drive::new();
        let mut dist = 1400.0f32;
        for &(until, speed, grass, slip) in plan {
            d.run(until, &daytona_corner, race, || {
                dist += speed * 0.05;
                daytona(speed, dist, grass, slip)
            });
        }
        d.got
    }

    #[test]
    fn one_incident_is_one_call_and_the_safety_call_when_it_gets_worse() {
        // Daytona, 26 September: a second in the grass at full speed, back on for 2.3 s, off again 150 m on braking
        // hard, down to walking pace in the gravel
        let plan = [
            (3.0, 66.0, false, 0.0),
            (4.0, 66.0, true, 0.0),
            (6.3, 60.0, false, 0.0),
            (7.0, 30.0, true, 0.0),
            (9.5, 2.0, true, 0.0),
            (15.0, 30.0, false, 0.0),
        ];
        let got = daytona_drive(&plan, true);
        let jack: Vec<String> =
            got.iter().filter(|c| c.coach == "Jack").map(|c| format!("{} {}", c.trigger, c.corner.as_deref().unwrap_or(""))).collect();
        assert_eq!(jack, ["aw_off_short Turn 4", "aw_off_rejoin West Horseshoe"]);
        let fred: Vec<&str> = got.iter().filter(|c| c.coach == "Fred").map(|c| c.trigger).collect();
        assert_eq!(fred, ["off", "off_slow"]);
        assert!(got.iter().filter(|c| c.coach == "Fred").all(|c| c.corner.is_none() && !c.urgent));
        assert_eq!(got[0].why, "off 1.0 s at speed");

        // In practice the corner coach speaks about it: Jack says nothing here, Fred hears of it all the same
        let practice = daytona_drive(&plan, false);
        let said: Vec<&str> = practice.iter().map(|c| c.trigger).collect();
        assert_eq!(said, ["off", "off_slow"]);
        assert!(practice.iter().all(|c| c.coach == "Fred"));

        // A spin, then sliding onto the grass slowly: still the one spin call
        let got = daytona_drive(
            &[
                (3.0, 50.0, false, 0.0),
                (4.0, 20.0, false, 70.0),   // sideways
                (4.6, 10.0, false, 150.0),  // backwards, on the track
                (6.0, 10.0, false, 0.0),    // stopped spinning: the incident ends after a second
                (9.0, 5.0, true, 0.0),      // then rolls onto the grass, slow, well within the same-incident time
                (15.0, 30.0, false, 0.0),
            ],
            true,
        );
        let jack: Vec<&str> = got.iter().filter(|c| c.coach == "Jack").map(|c| c.trigger).collect();
        assert_eq!(jack, ["aw_spin"]);
    }

    #[test]
    fn the_same_corner_again_is_said_instead_of_the_short_off_line() {
        // Two wheels... no: all four on the grass for a second at the same corner on three laps running
        let mut d = Drive::new();
        let corner = |_: f32| Some("McLeans".to_string());
        for lap in 0..3 {
            let start = lap as f64 * 100.0;
            let frame = move |grass: bool| TelemetryData { laps_completed: lap, ..daytona(60.0, 900.0, grass, 0.0) };
            d.run(start + 5.0, &corner, true, || frame(false));
            d.run(start + 6.0, &corner, true, || frame(true));
            d.run(start + 100.0, &corner, true, || frame(false));
        }
        let jack: Vec<String> = d.got.iter().filter(|c| c.coach == "Jack").map(|c| format!("{} ({})", c.trigger, c.why)).collect();
        // the third is within three laps of the repeat line, and within 90 s of nothing: the short line again
        assert_eq!(jack, ["aw_off_short (off 1.0 s at speed)", "aw_off_repeat (off number 2 at McLeans)", "aw_off_short (off 1.0 s at speed)"]);
        assert_eq!(d.got.iter().filter(|c| c.coach == "Fred" && c.trigger == "off").count(), 3);
    }

    fn race_room(set: impl Fn(&mut TelemetryData)) -> TelemetryData {
        let mut f = TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            speed: 50.0,
            gear: 4,
            lap_distance: 1200.0,
            track_length: 4000.0,
            local_velocity: [0.0, 0.0, -50.0],
            track_limit_warnings: 0,
            incident_points: 0,
            max_incident_points: 20,
            ..Default::default()
        };
        set(&mut f);
        f
    }

    fn zandvoort(d: f32) -> Option<String> {
        if (1100.0..1300.0).contains(&d) {
            Some("Tarzan".to_string())
        } else if (2900.0..3100.0).contains(&d) {
            Some("Hugenholtz".to_string())
        } else {
            None
        }
    }

    #[test]
    fn race_control_as_the_game_counts_it() {
        let mut d = Drive::new();
        d.run(2.0, &zandvoort, true, || race_room(|_| {}));
        d.run(3.0, &zandvoort, true, || race_room(|f| f.track_limit_warnings = 1));
        d.run(4.0, &zandvoort, true, || {
            race_room(|f| {
                f.track_limit_warnings = 1;
                f.yellow_places_gained = 1;
            })
        });
        d.run(5.0, &zandvoort, true, || {
            race_room(|f| {
                f.track_limit_warnings = 1;
                f.open_penalty = RacePenalty::SlowDown;
            })
        });
        for (until, points) in [(6.0, 10), (7.0, 12), (8.0, 15)] {
            d.run(until, &zandvoort, true, || {
                race_room(|f| {
                    f.track_limit_warnings = 1;
                    f.incident_points = points;
                })
            });
        }
        let said: Vec<String> = d
            .got
            .iter()
            .map(|c| {
                let corner = c.corner.as_ref().map(|x| format!(" {x}")).unwrap_or_default();
                let args = c
                    .args
                    .as_ref()
                    .map(|a| format!(" {}", a.iter().map(|x| x.to_string()).collect::<Vec<_>>().join("/")))
                    .unwrap_or_default();
                format!("{} {}{}{}", c.coach, c.trigger, corner, args)
            })
            .collect();
        assert_eq!(
            said,
            [
                "Carlo aw_track_limits Tarzan",
                "Carlo aw_yellow_give_back",
                "Carlo aw_penalty_slow_down",
                "Carlo aw_incident_points 10/20",
                "Carlo aw_incident_points 15/20",
            ]
        );
        assert_eq!(d.got[3].why, "10 of 20 incident points");

        // A yellow: the corner of the incident, not where the player is; none when the player caused it
        let mut yellow = Drive::new();
        yellow.run(3.0, &zandvoort, true, || race_room(|_| {}));
        yellow.run(5.0, &zandvoort, true, || {
            race_room(|f| {
                f.highest_flag = FlagColour::Yellow;
                f.yellow_at_lap_distance = 3000.0;
            })
        });
        assert_eq!(yellow.got.len(), 1);
        assert_eq!((yellow.got[0].trigger, yellow.got[0].corner.as_deref()), ("aw_flag_yellow", Some("Hugenholtz")));
        assert_eq!(yellow.got[0].why, "Yellow (None), incident at 3000 m, player at 1200 m");
        let mut own = Drive::new();
        own.run(3.0, &zandvoort, true, || race_room(|_| {}));
        own.run(5.0, &zandvoort, true, || {
            race_room(|f| {
                f.highest_flag = FlagColour::Yellow;
                f.yellow_caused_by_player = true;
            })
        });
        assert!(own.got.is_empty(), "{:?}", own.said());
    }

    #[test]
    fn the_flags_the_full_course_yellow_and_the_penalties() {
        let flag = |colour: FlagColour| move || race_room(|f| f.highest_flag = colour);
        let mut d = Drive::new();
        d.run(1.0, &zandvoort, true, flag(FlagColour::None));
        // a flag for a frame is no flag (AMS2 flips through them)
        d.run(1.3, &zandvoort, true, flag(FlagColour::Blue));
        d.run(2.0, &zandvoort, true, flag(FlagColour::None));
        assert!(d.got.is_empty());
        d.run(3.0, &zandvoort, true, flag(FlagColour::Blue));
        d.run(4.0, &zandvoort, true, flag(FlagColour::None));
        d.run(5.0, &zandvoort, true, flag(FlagColour::Blue)); // again within the minute: not said
        d.run(6.0, &zandvoort, true, flag(FlagColour::WhiteSlowCar));
        d.run(7.0, &zandvoort, true, flag(FlagColour::BlackAndWhite));
        d.run(8.0, &zandvoort, true, flag(FlagColour::Black));
        d.run(9.0, &zandvoort, true, flag(FlagColour::BlackOrangeCircle));
        d.run(10.0, &zandvoort, true, flag(FlagColour::Red));
        d.run(11.0, &zandvoort, true, flag(FlagColour::Green)); // no yellow was called: no green
        assert_eq!(
            d.said(),
            [
                "Carlo aw_flag_blue",
                "Carlo aw_flag_slow_car",
                "Carlo aw_track_limits",
                "Carlo aw_flag_black",
                "Carlo aw_flag_meatball",
                "Carlo aw_flag_red"
            ]
        );
        assert_eq!(d.got[2].corner.as_deref(), Some("Tarzan"));

        // The black and white flag right after a yellow is the warning for passing under it
        let mut d = Drive::new();
        d.run(1.0, &zandvoort, true, flag(FlagColour::Yellow));
        d.run(2.0, &zandvoort, true, flag(FlagColour::BlackAndWhite));
        assert_eq!(d.said(), ["Carlo aw_flag_yellow", "Carlo aw_warning_yellow"]);
        assert!(d.got[1].corner.is_none());

        // The full-course yellow, step by step; a yellow flag under it is not called again
        let fcy = |state: YellowFlagState, colour: FlagColour| {
            move || {
                race_room(|f| {
                    f.yellow_flag_state = state;
                    f.highest_flag = colour;
                })
            }
        };
        let mut d = Drive::new();
        d.run(1.0, &zandvoort, true, fcy(YellowFlagState::NoFlag, FlagColour::None));
        d.run(2.0, &zandvoort, true, fcy(YellowFlagState::Pending, FlagColour::None));
        d.run(3.0, &zandvoort, true, fcy(YellowFlagState::PitsClosed, FlagColour::Yellow));
        d.run(4.0, &zandvoort, true, fcy(YellowFlagState::PitLeadLap, FlagColour::Yellow));
        d.run(5.0, &zandvoort, true, fcy(YellowFlagState::PitsOpen, FlagColour::Yellow));
        d.run(6.0, &zandvoort, true, fcy(YellowFlagState::LastLap, FlagColour::Yellow));
        d.run(7.0, &zandvoort, true, fcy(YellowFlagState::Resume, FlagColour::Yellow));
        d.run(8.0, &zandvoort, true, fcy(YellowFlagState::RaceHalt, FlagColour::None));
        assert_eq!(
            d.said(),
            [
                "Carlo aw_fcy",
                "Carlo aw_fcy_pits_closed",
                "Carlo aw_fcy_pits_open",
                "Carlo aw_fcy_last_lap",
                "Carlo aw_fcy_resume",
                "Carlo aw_flag_red"
            ]
        );
        assert_eq!(d.got[2].why, "pits open (PitLeadLap)");

        // Penalties, with the reason where the game gives it
        for (schedule, reason, trigger) in [
            (PitSchedule::DriveThrough, -1, "aw_penalty_drive_through"),
            (PitSchedule::DriveThrough, 1, "aw_penalty_dt_cut"),
            (PitSchedule::DriveThrough, 2, "aw_penalty_dt_speeding"),
            (PitSchedule::DriveThrough, 3, "aw_penalty_dt_false_start"),
            (PitSchedule::DriveThrough, 4, "aw_penalty_dt_blue"),
            (PitSchedule::StopGo, 0, "aw_penalty_stop_go"),
            (PitSchedule::StopGo, 2, "aw_penalty_sg_cut"),
            (PitSchedule::StopGo, 3, "aw_penalty_sg_yellow"),
        ] {
            let mut d = Drive::new();
            d.run(0.2, &zandvoort, true, || {
                race_room(|f| {
                    f.pit_schedule = schedule;
                    f.penalty_reason = reason;
                })
            });
            assert_eq!(d.got.iter().map(|c| c.trigger).collect::<Vec<_>>(), [trigger]);
            assert!(d.got[0].urgent && d.got[0].coach == "Carlo");
        }
        let mut d = Drive::new();
        d.run(0.2, &zandvoort, true, || race_room(|f| f.open_penalty = RacePenalty::Time));
        assert_eq!(d.said(), ["Carlo aw_penalty_time"]);

        // Which of these the spotter switch decides
        for spotter in ["aw_flag_yellow", "aw_flag_red", "aw_fcy", "aw_fcy_resume"] {
            assert!(RaceAwareness::is_spotter_flag(spotter));
        }
        for carlo in ["aw_flag_black", "aw_flag_meatball", "aw_fcy_pits_closed", "aw_fcy_pits_open", "aw_track_limits", "aw_spin"] {
            assert!(!RaceAwareness::is_spotter_flag(carlo));
        }
    }

    #[test]
    fn a_reset_and_the_pit_lane_carry_nothing_over() {
        let mut d = Drive::new();
        d.run(1.0, &zandvoort, true, || race_room(|f| f.highest_flag = FlagColour::Blue));
        assert_eq!(d.said(), ["Carlo aw_flag_blue"]);
        d.aw.reset();
        d.got.clear();
        d.run(2.0, &zandvoort, true, || race_room(|f| f.highest_flag = FlagColour::Blue));
        assert_eq!(d.said(), ["Carlo aw_flag_blue"]);

        // An off that ends in the pit lane (towed, a reset to the garage) is dropped without a word
        let mut d = Drive::new();
        d.run(1.0, &daytona_corner, true, || daytona(60.0, 900.0, true, 0.0));
        d.run(5.0, &daytona_corner, true, || TelemetryData { pit_mode: PitMode::InGarage, ..daytona(0.0, 0.0, false, 0.0) });
        d.run(10.0, &daytona_corner, true, || daytona(60.0, 900.0, false, 0.0));
        assert!(d.got.is_empty(), "{:?}", d.said());
    }
}
