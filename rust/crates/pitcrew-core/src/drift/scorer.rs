//! Port of `Drift/DriftScorer.cs`.

use super::DriftProximity;
use crate::models::VehicleDamage;
use crate::models::TelemetryData;

/// `MathF.Max`: a NaN on either side gives NaN (Rust's `f32::max` would drop it).
fn max(a: f32, b: f32) -> f32 {
    if a != b {
        if !a.is_nan() {
            return if b < a { a } else { b };
        }
        return a;
    }
    if b.is_sign_negative() {
        a
    } else {
        b
    }
}

/// `MathF.Min`, as [`max`].
fn min(a: f32, b: f32) -> f32 {
    if a != b {
        if !a.is_nan() {
            return if a < b { a } else { b };
        }
        return a;
    }
    if a.is_sign_negative() {
        a
    } else {
        b
    }
}

/// `MathF.Sign`: -1, 0 or 1. The C# throws on NaN; this gives 0.
fn sign(v: f32) -> i32 {
    if v > 0.0 {
        1
    } else if v < 0.0 {
        -1
    } else {
        0
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum DriftState {
    #[default]
    Idle,
    Drifting,
    Linking,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum DriftEventKind {
    DriftStarted,
    Transition,
    DirectionChange,
    ChainBanked,
    NewBestChain,
    ChainLostSpin,
    ChainLostHit,
    ThrottleLifted,
    AngleTooShallow,
    AngleTooDeep,
    /// Just past a wall and away from it again. Value = the smallest room (m).
    NearMiss,
    /// Sideways together with another car. Value = the room between them (m).
    Tandem,
    /// All the way round and out of it at speed. Value = how many this run.
    Full360,
    /// A body panel off during the chain. Value = how many, Text = name of the part.
    PartLost,
    /// Crash: a wheel out of line (suspension or steering hit), off or flat. Chain lost.
    ChainLostCrash,
    /// A blow the chain survived (only with damage per part).
    Contact,
}

#[derive(Debug, Clone, PartialEq)]
pub struct DriftEvent {
    pub kind: DriftEventKind,
    /// Chain points at the moment of the event.
    pub points: f32,
    pub multiplier: f32,
    /// Extra: number of drifts in the chain, or the average angle.
    pub value: f32,
    /// Extra text, such as the name of a lost part.
    pub text: Option<String>,
}

impl DriftEvent {
    fn new(kind: DriftEventKind, points: f32, multiplier: f32, value: f32) -> Self {
        Self { kind, points, multiplier, value, text: None }
    }
}

/// Statistics of one drift run (session in drift mode).
#[derive(Debug, Clone, PartialEq)]
pub struct DriftRunStats {
    pub total_points: f32,
    pub best_chain_points: f32,
    pub chains_banked: i32,
    pub chains_lost: i32,
    pub points_lost: f32,
    pub transitions: i32,
    pub spins: i32,
    pub hits: i32,
    pub drift_seconds: f32,
    pub angle_seconds_sum: f32,
    pub max_angle_deg: f32,
    pub max_speed_kmh: f32,

    /// Part of the points that comes from driving tight (wall and tandem).
    pub bonus_points: f32,
    pub near_misses: i32,
    /// Touches you survived, with style points ([`DriftScorer::CLEAN_TOUCH_POINTS`]).
    pub clean_touches: i32,
    /// Whole turns that ended neatly (spins count apart).
    pub full_360s: i32,
    pub tandem_seconds: f32,
    /// Smallest measured room to a wall, NaN when nothing was measured (m).
    pub closest_wall: f32,
    /// Smallest room to the car next to you during a tandem (m).
    pub closest_tandem_gap: f32,

    /// Body panels that came off during a chain.
    pub parts_lost: i32,
    /// Chains that ended because a wheel was out of line, off or flat.
    pub crashes: i32,
    /// Part of the bonus that comes from damage (lost parts and body panels).
    pub damage_points: f32,
}

impl Default for DriftRunStats {
    fn default() -> Self {
        Self {
            total_points: 0.0,
            best_chain_points: 0.0,
            chains_banked: 0,
            chains_lost: 0,
            points_lost: 0.0,
            transitions: 0,
            spins: 0,
            hits: 0,
            drift_seconds: 0.0,
            angle_seconds_sum: 0.0,
            max_angle_deg: 0.0,
            max_speed_kmh: 0.0,
            bonus_points: 0.0,
            near_misses: 0,
            clean_touches: 0,
            full_360s: 0,
            tandem_seconds: 0.0,
            closest_wall: f32::NAN,
            closest_tandem_gap: f32::NAN,
            parts_lost: 0,
            crashes: 0,
            damage_points: 0.0,
        }
    }
}

impl DriftRunStats {
    pub fn average_angle_deg(&self) -> f32 {
        if self.drift_seconds > 0.0 {
            self.angle_seconds_sum / self.drift_seconds
        } else {
            0.0
        }
    }

    pub fn clear(&mut self) {
        *self = Self::default();
    }
}

/// What the C# `Event` subscribers get: the scorer as it stands at the moment of the event, and the event.
pub type DriftEventHandler = Box<dyn FnMut(&DriftScorer, &DriftEvent)>;

/// Scores drifting, apart from game, HUD and coach: telemetry goes in, points, statistics and events come out.
///
/// Terms:
///  - Drift: the car is sideways. Starts at 12 degrees of slip or more and 25 km/h, for 0.25 s (so a short jolt does
///    not count). Ends when the angle stays under 8 degrees for 0.5 s, under 20 km/h, at a spin or at a blow.
///  - Past 110 degrees it is no ordinary drift any more: either you go all the way round, or you lose it. That is not
///    a spin at once - only when you hang there longer than 1.5 s or drop under 25 km/h. If the car does turn a whole
///    turn and you come out of it at speed, it is a 360 and gives points.
///  - Chain: drifts that follow each other within 1.5 s. Every transition raises the multiplier by 0.25, a change of
///    direction (left <-> right) by 1.5 times as much, up to x5 at most. Points add up during the chain, but are only
///    banked when the chain ends neatly. Spin or blow: chain lost.
///  - Points per second: 100 x angle factor x speed factor x multiplier. The angle factor is at its maximum between
///    35 and 50 degrees; the speed factor is km/h / 100, capped at 2. That makes 1000 points per second the ceiling,
///    which the server uses as its plausibility limit.
///  - Bonus: driving tight gives extra points. Right along a wall counts up to +50%, close to another car that is
///    sideways itself (tandem) up to +60%, and brushing past a wall and away from it again is a "near miss" with a
///    bonus of its own. Those points are kept apart (`bonus_points`), so the server can check the base part on its
///    own and a leaderboard can show where they come from. Only BeamNG measures the surroundings; in a game that
///    cannot, the bonus is zero.
///  - Damage (only when the game knows it per part, BeamNG): a body panel that comes off during a chain (the bumper
///    against the wall) gives a lot, new damage to the body a little. A blow then no longer costs the chain by
///    itself: only when the suspension or steering is hit (a wheel out of line), a wheel is off or a tyre is flat is
///    it a crash and is the chain lost - or when the blow costs 40 km/h or more. Without that data every blow keeps
///    costing the chain, as before.
///
/// Slip angle: atan2(sideways, forward) from the local velocity in AMS2 axes (+x left, +z backwards). Positive = the
/// car slides away to the left. Sliding backwards the angle runs on to 180 degrees, so a spin can be recognised.
pub struct DriftScorer {
    /// A collision from this size (`last_collision_magnitude`) costs the chain.
    pub collision_threshold: f32,

    /// Deceleration above which it must have been a blow (m/s2).
    ///
    /// Every game reports collisions differently - BeamNG in joules of absorbed energy, AMS2 and LMU in a measure of
    /// their own - and on a touge that missed most touches: one session counted 11 spins and only 2 blows. Braking
    /// does not reach 4.5 g even on slicks, so such a drop in speed within one frame comes from a wall, not from the
    /// brake pedal.
    pub impact_deceleration: f32,

    phase: DriftState,
    slip_angle_deg: f32,
    multiplier: f32,
    chain_points: f32,
    chain_drifts: i32,
    stats: DriftRunStats,
    handler: Option<DriftEventHandler>,

    start_timer: f32,
    end_timer: f32,
    gap_timer: f32,
    start_side: i32,
    drift_side: i32,
    drift_time: f32,
    drift_angle_time: f32,
    lift_timer: f32,
    lift_reported: bool,
    spinning: bool,
    extreme_timer: f32,
    rotation: f32,
    prev_slip: f32,
    full_360_pending: bool,
    full_360_this_drift: bool,
    last_speed_kmh: f32,
    proximity: DriftProximity,
    near_miss_active: bool,
    near_miss_closest: f32,
    tandem_timer: f32,
    tandem_break_timer: f32,
    tandem_reported: bool,
    /// NaN = no frame seen yet. AMS2 leaves `last_collision_magnitude` at the old value after a blow; only a change
    /// is a new blow.
    last_collision: f32,
    /// Damage (when the game knows it): parts lost and destruction of the previous frame, and what was there
    /// already when the chain began.
    last_damage: Option<(i32, f32)>,
    alignment_base: f32,
    wheels_base: i32,
    /// After a blow: how long we have been looking (-1 = no blow being handled) and the speed before it.
    contact_timer: f32,
    contact_speed_before: f32,
    near_miss_blocked: bool,
    // What the running chain has in bonus, damage points and lost parts; only at banking to the stats.
    chain_bonus: f32,
    chain_damage: f32,
    chain_parts: i32,
}

impl Default for DriftScorer {
    fn default() -> Self {
        Self {
            collision_threshold: 500.0,
            impact_deceleration: 45.0,
            phase: DriftState::Idle,
            slip_angle_deg: 0.0,
            multiplier: 1.0,
            chain_points: 0.0,
            chain_drifts: 0,
            stats: DriftRunStats::default(),
            handler: None,
            start_timer: 0.0,
            end_timer: 0.0,
            gap_timer: 0.0,
            start_side: 0,
            drift_side: 0,
            drift_time: 0.0,
            drift_angle_time: 0.0,
            lift_timer: 0.0,
            lift_reported: false,
            spinning: false,
            extreme_timer: 0.0,
            rotation: 0.0,
            prev_slip: f32::NAN,
            full_360_pending: false,
            full_360_this_drift: false,
            last_speed_kmh: f32::NAN,
            proximity: DriftProximity::NONE,
            near_miss_active: false,
            near_miss_closest: f32::NAN,
            tandem_timer: 0.0,
            tandem_break_timer: 0.0,
            tandem_reported: false,
            last_collision: f32::NAN,
            last_damage: None,
            alignment_base: 0.0,
            wheels_base: 0,
            contact_timer: -1.0,
            contact_speed_before: 0.0,
            near_miss_blocked: false,
            chain_bonus: 0.0,
            chain_damage: 0.0,
            chain_parts: 0,
        }
    }
}

impl DriftScorer {
    pub const START_ANGLE_DEG: f32 = 12.0;
    pub const START_SPEED_KMH: f32 = 25.0;
    pub const START_HOLD_SECONDS: f32 = 0.25;
    pub const END_ANGLE_DEG: f32 = 8.0;
    pub const END_HOLD_SECONDS: f32 = 0.5;
    pub const END_SPEED_KMH: f32 = 20.0;
    /// Past this angle it is going round or losing it, no ordinary drift any more.
    pub const SPIN_ANGLE_DEG: f32 = 110.0;
    /// Hanging past that angle this long is a spin.
    pub const SPIN_HOLD_SECONDS: f32 = 1.5;
    /// Below this you are practically standing still: a spin too.
    pub const SPIN_SPEED_KMH: f32 = 25.0;
    /// This much turning on in one direction counts as a whole turn.
    pub const FULL_360_ROTATION_DEG: f32 = 300.0;
    /// And then you still have to drive away with it.
    pub const FULL_360_MIN_SPEED_KMH: f32 = 40.0;
    /// Points for a 360, times the multiplier.
    pub const FULL_360_POINTS: f32 = 500.0;
    pub const CHAIN_GAP_SECONDS: f32 = 1.5;
    pub const MULTIPLIER_STEP: f32 = 0.25;
    pub const DIRECTION_CHANGE_BONUS: f32 = 1.5;
    pub const MAX_MULTIPLIER: f32 = 5.0;
    pub const BASE_POINTS_PER_SECOND: f32 = 100.0;
    pub const MAX_SPEED_FACTOR: f32 = 2.0;
    pub const MAX_POINTS_PER_SECOND: f32 =
        Self::BASE_POINTS_PER_SECOND * Self::MAX_SPEED_FACTOR * Self::MAX_MULTIPLIER;

    /// From this much room next to the car a wall counts (m).
    pub const WALL_BONUS_DISTANCE: f32 = 1.2;
    /// Closer than this gives the full wall bonus (m).
    pub const WALL_FULL_BONUS_DISTANCE: f32 = 0.2;
    pub const WALL_MAX_BONUS: f32 = 0.5;

    /// This tight past a wall and away from it again: a near miss (m).
    pub const NEAR_MISS_DISTANCE: f32 = 0.5;
    /// Only above this much room is it past, so that shuffling does not count (m).
    pub const NEAR_MISS_CLEAR_DISTANCE: f32 = 1.0;
    pub const NEAR_MISS_MIN_SPEED_KMH: f32 = 40.0;
    /// Closer than this the car touched the wall: no near miss.
    pub const NEAR_MISS_CONTACT_DISTANCE: f32 = 0.03;
    /// Points for a near miss, times the multiplier and how tight it was.
    pub const NEAR_MISS_POINTS: f32 = 250.0;

    /// Closer than this gives the full tandem bonus (m between the cars).
    pub const TANDEM_FULL_GAP: f32 = 1.0;
    pub const TANDEM_MAX_GAP: f32 = 8.0;
    pub const TANDEM_MAX_BONUS: f32 = 0.6;
    pub const TANDEM_MIN_SPEED_KMH: f32 = 30.0;
    /// This long sideways together before it is called a tandem.
    pub const TANDEM_MIN_SECONDS: f32 = 1.5;
    /// The other must be sideways itself; otherwise you are just driving behind someone.
    pub const TANDEM_OTHER_SLIP_DEG: f32 = 10.0;
    /// This long apart before a next time is a new tandem again.
    const TANDEM_BREAK_SECONDS: f32 = 3.0;

    /// Points for a body panel that comes off during a chain, times the multiplier.
    pub const PART_LOST_POINTS: f32 = 1500.0;
    /// Points per whole car of new body damage during a chain (half of the destruction mode).
    pub const DAMAGE_POINTS_PER_UNIT: f32 = 5000.0;
    /// This much worse (0..1) the damage to suspension or steering must get: a wheel out of line.
    pub const ALIGNMENT_CRASH_RISE: f32 = 0.1;
    /// A blow that costs this much speed is a crash, also when nothing is broken (km/h).
    pub const HARD_HIT_SPEED_LOSS_KMH: f32 = 40.0;
    /// This long after a blow is looked at what it cost (s).
    pub const CONTACT_JUDGE_SECONDS: f32 = 0.5;
    /// Style points (times the multiplier) for a touch you survive: no 40 km/h lost, no spin. If a part comes off
    /// and the drift goes on, that part counts on top of it once more.
    /// In drifting, touching the wall and going on is the finest thing there is (8 October: "hitting something
    /// without losing car control or ripping off your bumper should give style points").
    pub const CLEAN_TOUCH_POINTS: f32 = 750.0;

    // Below this speed a drop in speed is no blow but just coming to a stop.
    const IMPACT_MIN_SPEED_KMH: f32 = 25.0;

    // Throttle lifted in the middle of a drift: only seen as a mistake after this time.
    const THROTTLE_LIFT_SECONDS: f32 = 0.35;
    const THROTTLE_LIFT_LEVEL: f32 = 0.15;
    const MIN_SLIP_SPEED_MS: f32 = 3.0;

    pub fn new() -> Self {
        Self::default()
    }

    /// The one subscriber of the C# `Event`: called at the moment an event happens, with the scorer as it then is.
    /// `None` removes it.
    pub fn set_event_handler(&mut self, handler: Option<DriftEventHandler>) {
        self.handler = handler;
    }

    pub fn phase(&self) -> DriftState {
        self.phase
    }
    pub fn slip_angle_deg(&self) -> f32 {
        self.slip_angle_deg
    }
    pub fn multiplier(&self) -> f32 {
        self.multiplier
    }
    /// Points of the running chain (not banked yet).
    pub fn chain_points(&self) -> f32 {
        self.chain_points
    }
    pub fn chain_drifts(&self) -> i32 {
        self.chain_drifts
    }
    pub fn stats(&self) -> &DriftRunStats {
        &self.stats
    }

    pub fn reset(&mut self) {
        self.phase = DriftState::Idle;
        self.slip_angle_deg = 0.0;
        self.multiplier = 1.0;
        self.chain_points = 0.0;
        self.chain_drifts = 0;
        self.stats.clear();
        self.start_timer = 0.0;
        self.end_timer = 0.0;
        self.gap_timer = 0.0;
        self.start_side = 0;
        self.drift_side = 0;
        self.spinning = false;
        self.extreme_timer = 0.0;
        self.rotation = 0.0;
        self.prev_slip = f32::NAN;
        self.full_360_pending = false;
        self.full_360_this_drift = false;
        self.last_collision = f32::NAN;
        self.last_speed_kmh = f32::NAN;
        self.proximity = DriftProximity::NONE;
        self.last_damage = None;
        self.alignment_base = 0.0;
        self.wheels_base = 0;
        self.contact_timer = -1.0;
        self.chain_bonus = 0.0;
        self.chain_damage = 0.0;
        self.chain_parts = 0;
        self.reset_proximity_tracking();
        self.reset_drift_tracking();
    }

    pub fn compute_slip_angle_deg(t: &TelemetryData) -> f32 {
        let lateral = t.local_velocity[0];
        let forward = -t.local_velocity[2];
        if (lateral * lateral + forward * forward).sqrt() < Self::MIN_SLIP_SPEED_MS {
            return 0.0;
        }
        lateral.atan2(forward) * 180.0 / std::f32::consts::PI
    }

    /// Processes one telemetry frame; `dt` in seconds since the previous one. `proximity` is the room around the
    /// car when the game knows it ([`DriftProximity::NONE`] otherwise), `damage` the damage per part when the game
    /// knows it (BeamNG).
    pub fn update_telemetry(&mut self, t: &TelemetryData, dt: f32, proximity: DriftProximity, damage: Option<&VehicleDamage>) {
        self.update(
            dt,
            Self::compute_slip_angle_deg(t),
            t.speed_kph(),
            t.throttle,
            t.last_collision_magnitude,
            proximity,
            damage,
        );
    }

    #[allow(clippy::too_many_arguments)]
    pub fn update(
        &mut self,
        dt: f32,
        slip_deg: f32,
        speed_kmh: f32,
        throttle: f32,
        collision_magnitude: f32,
        proximity: DriftProximity,
        damage: Option<&VehicleDamage>,
    ) {
        // Written so that a NaN goes on, as the C# comparison lets it.
        if dt <= 0.0 || dt > 1.0 {
            return; // pause or hitch: do not count as driving time
        }
        self.proximity = proximity;
        self.slip_angle_deg = slip_deg;
        let angle = slip_deg.abs();
        let side = sign(slip_deg);

        // Spin and blow go before everything: in a chain they cost it. Both count once per event, not per frame
        // they last.
        let mut new_hit = !self.last_collision.is_nan()
            && collision_magnitude >= self.collision_threshold
            && (collision_magnitude - self.last_collision).abs() > 0.001;
        self.last_collision = collision_magnitude;

        // Second proof: a deceleration no brake can cause.
        if !self.last_speed_kmh.is_nan()
            && self.last_speed_kmh >= Self::IMPACT_MIN_SPEED_KMH
            && (self.last_speed_kmh - speed_kmh) / 3.6 / dt > self.impact_deceleration
        {
            new_hit = true;
        }
        let speed_before = if self.last_speed_kmh.is_nan() { speed_kmh } else { self.last_speed_kmh };
        self.last_speed_kmh = speed_kmh;

        // With damage per part a blow is only a crash when something at the wheels is broken; that comes out of
        // track_damage below. Here only: look at what the blow costs.
        if let Some(d) = damage {
            if self.track_damage(d) {
                return; // crash: chain lost
            }
        }
        // A game without damage per part (AC) judges the blow the same way, only on what it costs in speed.
        if self.contact_timer >= 0.0 {
            self.contact_timer += dt;
            if self.phase != DriftState::Idle && self.contact_speed_before - speed_kmh >= Self::HARD_HIT_SPEED_LOSS_KMH {
                self.contact_timer = -1.0;
                self.lose_chain(DriftEventKind::ChainLostHit);
                self.start_timer = 0.0;
                return;
            }
            if self.contact_timer >= Self::CONTACT_JUDGE_SECONDS {
                self.contact_timer = -1.0;
                if self.phase != DriftState::Idle && !self.spinning {
                    // Also when a part came off: the drift went on, that is style (8 October). The part itself
                    // counts apart with that (PART_LOST_POINTS).
                    let points = Self::CLEAN_TOUCH_POINTS * self.multiplier;
                    self.chain_points += points;
                    self.chain_bonus += points;
                    self.stats.clean_touches += 1;
                    self.raise(DriftEvent::new(DriftEventKind::Contact, self.chain_points, self.multiplier, points));
                }
            }
        }

        self.track_rotation(slip_deg);

        // Past the extreme angle: going round or losing it. It is only a spin when you hang in it too long or come
        // to a stop - not as soon as you get into it.
        let extreme = angle > Self::SPIN_ANGLE_DEG;
        if self.spinning && angle < 90.0 {
            self.spinning = false;
        }

        // The whole turn is usually only full when the car is back under the extreme angle already (300 degrees on
        // from 40 is 340, which is -20). So keep it outside the branch below, otherwise it is never seen. Turning on
        // this much in one direction is only possible through the extreme angle, so this does not go off by accident.
        if self.rotation.abs() >= Self::FULL_360_ROTATION_DEG {
            self.full_360_pending = true;
        }

        if extreme {
            self.extreme_timer += dt;
        } else {
            // Came out of it at speed after a whole turn: that is a 360.
            if self.full_360_pending && speed_kmh >= Self::FULL_360_MIN_SPEED_KMH && self.phase == DriftState::Drifting {
                self.bank_full_360();
            }
            self.extreme_timer = 0.0;
            self.full_360_pending = false;
        }

        if !self.spinning && extreme && (self.extreme_timer >= Self::SPIN_HOLD_SECONDS || speed_kmh < Self::SPIN_SPEED_KMH) {
            self.spinning = true;
            self.extreme_timer = 0.0;
            self.rotation = 0.0;
            self.full_360_pending = false;
            self.stats.spins += 1;
            if self.phase != DriftState::Idle {
                self.lose_chain(DriftEventKind::ChainLostSpin);
            }
        }
        if new_hit {
            self.stats.hits += 1;
            // Hit is not missed: the running near miss lapses without points, and along the same wall no new one
            // comes until you are away from it again (a touch that leaves the chain standing otherwise got a near
            // miss right after it).
            self.near_miss_active = false;
            self.near_miss_closest = f32::NAN;
            self.near_miss_blocked = true;
            if self.phase != DriftState::Idle && speed_before - speed_kmh >= Self::HARD_HIT_SPEED_LOSS_KMH {
                // The blow costs 40 km/h in one frame already: not a touch but a wall.
                self.contact_timer = -1.0;
                self.lose_chain(DriftEventKind::ChainLostHit);
                self.start_timer = 0.0;
                return;
            }
            if self.contact_timer < 0.0 && self.phase != DriftState::Idle {
                // First look at what the blow costs (see above). A blow outside a chain costs nothing, and may not
                // cost a chain that is just beginning anything either.
                self.contact_timer = 0.0;
                self.contact_speed_before = speed_before;
            }
        }
        if self.spinning {
            self.start_timer = 0.0;
            return;
        }
        // While going round do not begin a new drift: that is one movement.
        if extreme && self.phase == DriftState::Idle {
            return;
        }

        match self.phase {
            DriftState::Idle | DriftState::Linking => {
                if self.phase == DriftState::Linking {
                    self.gap_timer += dt;
                    if self.gap_timer > Self::CHAIN_GAP_SECONDS {
                        self.bank_chain();
                        // falls through to starting: a new drift can begin at once
                    }
                }
                if angle >= Self::START_ANGLE_DEG && speed_kmh >= Self::START_SPEED_KMH {
                    if self.start_timer > 0.0 && side != self.start_side {
                        self.start_timer = 0.0;
                    }
                    self.start_side = side;
                    self.start_timer += dt;
                    if self.start_timer >= Self::START_HOLD_SECONDS {
                        self.start_drift(side);
                    }
                } else {
                    self.start_timer = 0.0;
                }
            }

            DriftState::Drifting => {
                self.score(dt, angle, speed_kmh);
                self.track_throttle(dt, throttle);
                self.track_proximity(dt, speed_kmh);

                // Direction thrown over without coming under the end angle: counts as a transition. Not past the
                // extreme angle: there the sign changes because the angle passes 180 degrees, and that is the same
                // movement, not a new drift.
                if !extreme && side != 0 && side != self.drift_side && angle >= Self::START_ANGLE_DEG {
                    self.end_drift();
                    self.start_drift(side);
                } else if speed_kmh < Self::END_SPEED_KMH {
                    self.end_drift();
                    self.bank_chain();
                } else if angle < Self::END_ANGLE_DEG {
                    self.end_timer += dt;
                    if self.end_timer >= Self::END_HOLD_SECONDS {
                        self.end_drift();
                        self.phase = DriftState::Linking;
                        self.gap_timer = self.end_timer; // the run-out already counts as time in between
                    }
                } else {
                    self.end_timer = 0.0;
                }
            }
        }
    }

    /// Rounds off the run: a running chain is still banked.
    pub fn finish(&mut self) -> &DriftRunStats {
        if self.phase == DriftState::Drifting {
            self.end_drift();
        }
        if self.phase != DriftState::Idle {
            self.bank_chain();
        }
        &self.stats
    }

    // ─── internal ─────────────────────────────────────────────────────────

    fn start_drift(&mut self, side: i32) {
        let linked = self.phase == DriftState::Linking || self.phase == DriftState::Drifting;
        if linked && self.chain_drifts > 0 {
            let direction_change = side != 0 && self.drift_side != 0 && side != self.drift_side;
            let step = Self::MULTIPLIER_STEP * if direction_change { Self::DIRECTION_CHANGE_BONUS } else { 1.0 };
            self.multiplier = min(Self::MAX_MULTIPLIER, self.multiplier + step);
            self.stats.transitions += 1;
            self.raise(DriftEvent::new(
                if direction_change { DriftEventKind::DirectionChange } else { DriftEventKind::Transition },
                self.chain_points,
                self.multiplier,
                0.0,
            ));
        } else {
            self.multiplier = 1.0;
            self.chain_points = 0.0;
            self.chain_drifts = 0;
            self.raise(DriftEvent::new(DriftEventKind::DriftStarted, 0.0, self.multiplier, 0.0));
        }

        self.phase = DriftState::Drifting;
        self.drift_side = side;
        self.chain_drifts += 1;
        self.start_timer = 0.0;
        self.end_timer = 0.0;
        self.gap_timer = 0.0;
        self.reset_drift_tracking();
    }

    fn score(&mut self, dt: f32, angle: f32, speed_kmh: f32) {
        let points = Self::BASE_POINTS_PER_SECOND
            * Self::angle_factor(angle)
            * min(speed_kmh / 100.0, Self::MAX_SPEED_FACTOR)
            * self.multiplier
            * dt;
        let bonus = points * self.bonus_factor(speed_kmh);
        self.chain_points += points + bonus;
        self.chain_bonus += bonus;

        // The run-out under the end angle (while we still wait whether the drift is really over) is no sideways
        // time: do not count it in time and average angle.
        if angle < Self::END_ANGLE_DEG {
            return;
        }
        self.drift_time += dt;
        self.drift_angle_time += angle * dt;
        self.stats.drift_seconds += dt;
        self.stats.angle_seconds_sum += angle * dt;
        self.stats.max_angle_deg = max(self.stats.max_angle_deg, angle);
        self.stats.max_speed_kmh = max(self.stats.max_speed_kmh, speed_kmh);
    }

    fn track_throttle(&mut self, dt: f32, throttle: f32) {
        if throttle < Self::THROTTLE_LIFT_LEVEL {
            self.lift_timer += dt;
            if !self.lift_reported && self.lift_timer >= Self::THROTTLE_LIFT_SECONDS && self.drift_time > 0.5 {
                self.lift_reported = true;
                self.raise(DriftEvent::new(DriftEventKind::ThrottleLifted, self.chain_points, self.multiplier, 0.0));
            }
        } else {
            self.lift_timer = 0.0;
        }
    }

    /// Keeps track of how far the car turns on in one direction relative to its driving direction. During a 360
    /// that runs on to a whole turn; in ordinary drifting it swings back and forth, and then the count starts again.
    fn track_rotation(&mut self, slip_deg: f32) {
        if !self.prev_slip.is_nan() {
            let mut delta = slip_deg - self.prev_slip;
            // The angle jumps from +180 to -180 when the car turns all the way round.
            if delta > 180.0 {
                delta -= 360.0;
            } else if delta < -180.0 {
                delta += 360.0;
            }

            if self.rotation != 0.0 && delta.abs() > 0.5 && sign(delta) != sign(self.rotation) {
                self.rotation = 0.0;
            }
            self.rotation += delta;
        }
        self.prev_slip = slip_deg;
    }

    /// Banks a 360: all the way round and out of it at speed.
    fn bank_full_360(&mut self) {
        self.full_360_pending = false;
        self.full_360_this_drift = true;
        self.rotation = 0.0;
        self.stats.full_360s += 1;
        let points = Self::FULL_360_POINTS * self.multiplier;
        self.chain_points += points;
        self.chain_bonus += points;
        self.raise(DriftEvent::new(
            DriftEventKind::Full360,
            self.chain_points,
            self.multiplier,
            self.stats.full_360s as f32,
        ));
    }

    /// Damage during a chain: a wheel out of line, off or flat is a crash (true: chain lost), a body panel off gives
    /// a lot, new body damage a little. Damage from before the chain does not count: outside a chain the base just
    /// moves along.
    fn track_damage(&mut self, d: &VehicleDamage) -> bool {
        let prev = self.last_damage;
        self.last_damage = Some((d.parts_lost, d.destruction));
        let wheel_bits = d.wheels_broken | d.tyres_deflated;
        // First frame, or the vehicle was repaired (reset in the game): what there is now, is the base.
        let (prev_parts_lost, prev_destruction) = match prev {
            Some((parts_lost, destruction))
                if !(d.parts_lost < parts_lost || d.destruction < destruction - 0.05)
                    && self.phase != DriftState::Idle =>
            {
                (parts_lost, destruction)
            }
            _ => {
                self.alignment_base = d.alignment_damage;
                self.wheels_base = wheel_bits;
                return false;
            }
        };

        if d.alignment_damage >= self.alignment_base + Self::ALIGNMENT_CRASH_RISE || (wheel_bits & !self.wheels_base) != 0 {
            self.stats.crashes += 1;
            self.contact_timer = -1.0;
            self.alignment_base = d.alignment_damage;
            self.wheels_base = wheel_bits;
            self.lose_chain(DriftEventKind::ChainLostCrash);
            self.start_timer = 0.0;
            return true;
        }

        let lost = d.parts_lost - prev_parts_lost;
        if lost > 0 {
            let points = Self::PART_LOST_POINTS * self.multiplier * lost as f32;
            self.chain_points += points;
            self.chain_bonus += points;
            self.chain_damage += points;
            self.chain_parts += lost;
            self.raise(DriftEvent {
                kind: DriftEventKind::PartLost,
                points: self.chain_points,
                multiplier: self.multiplier,
                value: lost as f32,
                text: Some(d.last_lost_part.clone()),
            });
        }
        let rise = d.destruction - prev_destruction;
        if rise > 0.0 {
            let points = rise * Self::DAMAGE_POINTS_PER_UNIT * self.multiplier;
            self.chain_points += points;
            self.chain_bonus += points;
            self.chain_damage += points;
        }
        false
    }

    /// How much comes on top of the points because it is tight (0 = plenty of room).
    fn bonus_factor(&self, speed_kmh: f32) -> f32 {
        let mut factor = 0.0f32;
        if self.proximity.has_wall() && self.proximity.wall_nearest < Self::WALL_BONUS_DISTANCE {
            factor += Self::WALL_MAX_BONUS
                * ((Self::WALL_BONUS_DISTANCE - self.proximity.wall_nearest)
                    / (Self::WALL_BONUS_DISTANCE - Self::WALL_FULL_BONUS_DISTANCE))
                    .clamp(0.0, 1.0);
        }
        if self.is_tandem(speed_kmh) {
            factor += Self::TANDEM_MAX_BONUS
                * ((Self::TANDEM_MAX_GAP - self.proximity.other_gap) / (Self::TANDEM_MAX_GAP - Self::TANDEM_FULL_GAP))
                    .clamp(0.0, 1.0);
        }
        factor
    }

    /// Sideways together: close to a car that drifts itself, both at speed.
    fn is_tandem(&self, speed_kmh: f32) -> bool {
        self.proximity.has_other()
            && self.proximity.other_gap <= Self::TANDEM_MAX_GAP
            && speed_kmh >= Self::TANDEM_MIN_SPEED_KMH
            && self.proximity.other_speed_kmh() >= Self::TANDEM_MIN_SPEED_KMH
            && self.proximity.other_slip_deg.abs() >= Self::TANDEM_OTHER_SLIP_DEG
    }

    fn track_proximity(&mut self, dt: f32, speed_kmh: f32) {
        if self.proximity.has_wall() {
            let wall = self.proximity.wall_nearest;
            self.stats.closest_wall =
                if self.stats.closest_wall.is_nan() { wall } else { min(self.stats.closest_wall, wall) };
            if self.near_miss_blocked {
                if wall >= Self::NEAR_MISS_CLEAR_DISTANCE {
                    self.near_miss_blocked = false;
                }
            } else if wall <= Self::NEAR_MISS_DISTANCE && speed_kmh >= Self::NEAR_MISS_MIN_SPEED_KMH {
                self.near_miss_active = true;
                self.near_miss_closest =
                    if self.near_miss_closest.is_nan() { wall } else { min(self.near_miss_closest, wall) };
            } else if self.near_miss_active && wall >= Self::NEAR_MISS_CLEAR_DISTANCE {
                self.bank_near_miss();
            }
        } else if self.near_miss_active {
            self.bank_near_miss(); // nothing near any more: we are past it
        } else {
            self.near_miss_blocked = false;
        }

        if self.is_tandem(speed_kmh) {
            self.tandem_timer += dt;
            self.tandem_break_timer = 0.0;
            self.stats.tandem_seconds += dt;
            let gap = self.proximity.other_gap;
            self.stats.closest_tandem_gap =
                if self.stats.closest_tandem_gap.is_nan() { gap } else { min(self.stats.closest_tandem_gap, gap) };
            if !self.tandem_reported && self.tandem_timer >= Self::TANDEM_MIN_SECONDS {
                self.tandem_reported = true;
                self.raise(DriftEvent::new(DriftEventKind::Tandem, self.chain_points, self.multiplier, gap));
            }
        } else {
            self.tandem_timer = 0.0;
            self.tandem_break_timer += dt;
            // Only after a while apart does the next time count as a new tandem again.
            if self.tandem_break_timer >= Self::TANDEM_BREAK_SECONDS {
                self.tandem_reported = false;
            }
        }
    }

    /// Banks a near miss: the tighter, the more points.
    fn bank_near_miss(&mut self) {
        let closest = self.near_miss_closest;
        self.near_miss_active = false;
        self.near_miss_closest = f32::NAN;
        if closest.is_nan() || self.phase == DriftState::Idle {
            return;
        }
        // 0 m is the wall touched, not missed (8 October: "ruimte=0,00m" paid the full near-miss bonus in AC and
        // BeamNG).
        if closest < Self::NEAR_MISS_CONTACT_DISTANCE {
            return;
        }

        self.stats.near_misses += 1;
        let points = Self::NEAR_MISS_POINTS * self.multiplier * max(0.2, 1.0 - closest / Self::NEAR_MISS_DISTANCE);
        self.chain_points += points;
        self.chain_bonus += points;
        self.raise(DriftEvent::new(DriftEventKind::NearMiss, self.chain_points, self.multiplier, closest));
    }

    fn reset_proximity_tracking(&mut self) {
        self.near_miss_blocked = false;
        self.near_miss_active = false;
        self.near_miss_closest = f32::NAN;
        self.tandem_timer = 0.0;
        self.tandem_break_timer = 0.0;
        self.tandem_reported = false;
    }

    fn end_drift(&mut self) {
        // Still along the wall when the drift ended: then it was made.
        if self.near_miss_active {
            self.bank_near_miss();
        }
        if self.drift_time >= 1.0 {
            let avg = self.drift_angle_time / self.drift_time;
            if avg < 20.0 {
                self.raise(DriftEvent::new(DriftEventKind::AngleTooShallow, self.chain_points, self.multiplier, avg));
            }
            // After a 360 a high average is no mistake but the intention.
            else if avg > 70.0 && !self.full_360_this_drift {
                self.raise(DriftEvent::new(DriftEventKind::AngleTooDeep, self.chain_points, self.multiplier, avg));
            }
        }
        self.reset_drift_tracking();
    }

    fn bank_chain(&mut self) {
        if self.chain_drifts > 0 && self.chain_points > 0.0 {
            self.stats.total_points += self.chain_points;
            // The part of the chain that was bonus or damage only goes along now: a lost chain counts nowhere
            // (otherwise the bonus could get bigger than the total).
            self.stats.bonus_points += self.chain_bonus;
            self.stats.damage_points += self.chain_damage;
            self.stats.parts_lost += self.chain_parts;
            self.stats.chains_banked += 1;
            let best = self.chain_points > self.stats.best_chain_points;
            if best {
                self.stats.best_chain_points = self.chain_points;
            }
            self.raise(DriftEvent::new(
                DriftEventKind::ChainBanked,
                self.chain_points,
                self.multiplier,
                self.chain_drifts as f32,
            ));
            if best {
                self.raise(DriftEvent::new(
                    DriftEventKind::NewBestChain,
                    self.chain_points,
                    self.multiplier,
                    self.chain_drifts as f32,
                ));
            }
        }
        self.clear_chain();
    }

    fn lose_chain(&mut self, reason: DriftEventKind) {
        if self.chain_drifts > 0 && self.chain_points > 0.0 {
            self.stats.chains_lost += 1;
            self.stats.points_lost += self.chain_points;
        }
        self.raise(DriftEvent::new(reason, self.chain_points, self.multiplier, self.chain_drifts as f32));
        self.clear_chain();
    }

    fn clear_chain(&mut self) {
        self.chain_bonus = 0.0;
        self.chain_damage = 0.0;
        self.chain_parts = 0;
        self.reset_proximity_tracking();
        self.phase = DriftState::Idle;
        self.chain_points = 0.0;
        self.chain_drifts = 0;
        self.multiplier = 1.0;
        self.gap_timer = 0.0;
        self.end_timer = 0.0;
        self.drift_side = 0;
        self.reset_drift_tracking();
    }

    fn reset_drift_tracking(&mut self) {
        self.full_360_this_drift = false;
        self.drift_time = 0.0;
        self.drift_angle_time = 0.0;
        self.lift_timer = 0.0;
        self.lift_reported = false;
    }

    /// 0 under the start angle, rising to 1 at 35 degrees, full up to 50, falling after that: 0.5 at 90 degrees and
    /// 0 at the spin limit. Much angle is fine, but standing sideways and still is no drift.
    pub fn angle_factor(angle_deg: f32) -> f32 {
        if angle_deg < Self::START_ANGLE_DEG {
            return 0.0;
        }
        if angle_deg < 35.0 {
            return 0.3 + 0.7 * (angle_deg - Self::START_ANGLE_DEG) / (35.0 - Self::START_ANGLE_DEG);
        }
        if angle_deg <= 50.0 {
            return 1.0;
        }
        if angle_deg <= 90.0 {
            return 1.0 - 0.5 * (angle_deg - 50.0) / 40.0;
        }
        max(0.0, 0.5 - 0.5 * (angle_deg - 90.0) / (Self::SPIN_ANGLE_DEG - 90.0))
    }

    fn raise(&mut self, e: DriftEvent) {
        if let Some(mut handler) = self.handler.take() {
            handler(self, &e);
            self.handler = Some(handler);
        }
    }
}

#[cfg(test)]
mod tests {
    //! The cases of `tools/drift-sim`: synthetic rides at 20 Hz (as the app reads), each with the outcome the rules
    //! in the scorer give.

    use super::*;
    use std::cell::RefCell;
    use std::rc::Rc;

    const DT: f32 = 0.05;

    /// One stretch of a ride: seconds, angle at the start, angle at the end, km/h, throttle, collision.
    type Part = (f32, f32, f32, f32, f32, f32);

    struct Ride {
        scorer: DriftScorer,
        events: Vec<DriftEvent>,
    }

    impl Ride {
        fn count(&self, kind: DriftEventKind) -> usize {
            self.events.iter().filter(|e| e.kind == kind).count()
        }
        fn first(&self, kind: DriftEventKind) -> &DriftEvent {
            self.events.iter().find(|e| e.kind == kind).unwrap_or_else(|| panic!("no {kind:?}"))
        }
        fn stats(&self) -> &DriftRunStats {
            self.scorer.stats()
        }
    }

    fn wrap(mut deg: f32) -> f32 {
        while deg > 180.0 {
            deg -= 360.0;
        }
        while deg <= -180.0 {
            deg += 360.0;
        }
        deg
    }

    fn listening_scorer() -> (DriftScorer, Rc<RefCell<Vec<DriftEvent>>>) {
        let events = Rc::new(RefCell::new(Vec::new()));
        let sink = events.clone();
        let mut scorer = DriftScorer::new();
        scorer.set_event_handler(Some(Box::new(move |_, e| sink.borrow_mut().push(e.clone()))));
        (scorer, events)
    }

    fn done(mut scorer: DriftScorer, events: Rc<RefCell<Vec<DriftEvent>>>, finish: bool) -> Ride {
        if finish {
            scorer.finish();
        }
        scorer.set_event_handler(None);
        let events = events.borrow().clone();
        Ride { scorer, events }
    }

    /// `prox` and `damage` give, per second since the start, how tight it is and what is broken at that moment.
    fn ride_full(
        parts: &[Part],
        prox: impl Fn(f32) -> DriftProximity,
        damage: Option<&dyn Fn(f32) -> VehicleDamage>,
        finish: bool,
    ) -> Ride {
        let (mut scorer, events) = listening_scorer();
        let mut previous_kmh = parts.first().map_or(0.0, |p| p.3);
        let mut elapsed = 0.0f32;
        for &(seconds, from, to, kmh, throttle, collision) in parts {
            let steps = (seconds / DT).round_ties_even() as i32;
            for i in 0..steps {
                let progress = if steps == 1 { 1.0 } else { i as f32 / (steps - 1) as f32 };
                // Wrapped to -180..180, so a ride that goes all the way round can be written as 40 -> 400; the
                // scorer gets the angle as the game gives it.
                let angle = wrap(from + (to - from) * progress);
                let speed = previous_kmh + (kmh - previous_kmh) * progress;
                let d = damage.map(|f| f(elapsed));
                scorer.update(DT, angle, speed, throttle, collision, prox(elapsed), d.as_ref());
                elapsed += DT;
            }
            previous_kmh = kmh;
        }
        done(scorer, events, finish)
    }

    fn ride(parts: &[Part]) -> Ride {
        ride_full(parts, |_| DriftProximity::NONE, None, true)
    }

    fn ride_prox(prox: impl Fn(f32) -> DriftProximity, parts: &[Part]) -> Ride {
        ride_full(parts, prox, None, true)
    }

    fn ride_damage(damage: impl Fn(f32) -> VehicleDamage, parts: &[Part]) -> Ride {
        ride_full(parts, |_| DriftProximity::NONE, Some(&damage), true)
    }

    /// A wall at this many metres.
    fn wall(meters: f32) -> DriftProximity {
        DriftProximity { wall_nearest: meters, wall_left: meters, wall_bearing_deg: -90.0, ..DriftProximity::NONE }
    }

    /// Another car that is sideways itself.
    fn other(gap: f32, slip_deg: f32) -> DriftProximity {
        DriftProximity {
            other_count: 1,
            other_gap: gap,
            other_bearing_deg: 80.0,
            other_speed: 20.0,
            other_slip_deg: slip_deg,
            ..DriftProximity::NONE
        }
    }

    fn dmg(destruction: f32, lost: i32, align: f32, flat: i32) -> VehicleDamage {
        VehicleDamage {
            destruction,
            parts_damaged: 0,
            parts_lost: lost,
            last_lost_part: if lost > 0 { "Front Bumper".into() } else { String::new() },
            alignment_damage: align,
            alignment_axle: if align > 0.0 { 1 } else { 0 },
            wheels_broken: 0,
            tyres_deflated: flat,
        }
    }

    #[test]
    fn straight_on_and_a_short_jolt_give_nothing() {
        let r = ride(&[(10.0, 0.0, 0.0, 120.0, 1.0, 0.0)]);
        assert!(r.stats().total_points == 0.0 && r.events.is_empty());
        // A jolt of 20 degrees for 0.15 s is shorter than the 0.25 s a drift needs.
        let r = ride(&[(1.0, 0.0, 0.0, 80.0, 1.0, 0.0), (0.15, 20.0, 20.0, 80.0, 1.0, 0.0), (2.0, 0.0, 0.0, 80.0, 1.0, 0.0)]);
        assert!(r.stats().total_points == 0.0 && r.count(DriftEventKind::DriftStarted) == 0);
    }

    #[test]
    fn one_neat_drift_is_banked() {
        let r = ride_full(
            &[(3.0, 40.0, 40.0, 80.0, 0.8, 0.0), (3.0, 2.0, 2.0, 80.0, 0.5, 0.0)],
            |_| DriftProximity::NONE,
            None,
            false,
        );
        // 3 s sideways, of which 0.25 s build-up; 100 x 1.0 x 0.8 = 80 points per second.
        let expected = 80.0 * (3.0 - 0.25);
        assert_eq!(r.stats().chains_banked, 1);
        assert!((r.stats().total_points - expected).abs() < 10.0, "{}", r.stats().total_points);
        assert!((r.stats().average_angle_deg() - 40.0).abs() < 1.0);
        assert_eq!(r.stats().max_speed_kmh, 80.0);
        assert_eq!((r.count(DriftEventKind::ChainBanked), r.count(DriftEventKind::NewBestChain)), (1, 1));
        assert_eq!(r.first(DriftEventKind::ChainBanked).value, 1.0);
        assert_eq!(r.scorer.phase(), DriftState::Idle);
        // The order the events came in.
        let kinds: Vec<_> = r.events.iter().map(|e| e.kind).collect();
        assert_eq!(kinds, [DriftEventKind::DriftStarted, DriftEventKind::ChainBanked, DriftEventKind::NewBestChain]);
    }

    #[test]
    fn a_change_of_direction_inside_a_chain_and_the_same_drifts_apart() {
        let chained = ride_full(
            &[
                (2.0, 40.0, 40.0, 80.0, 0.8, 0.0),
                (0.3, 40.0, -40.0, 80.0, 0.8, 0.0),
                (2.0, -40.0, -40.0, 80.0, 0.8, 0.0),
                (3.0, 0.0, 0.0, 80.0, 0.5, 0.0),
            ],
            |_| DriftProximity::NONE,
            None,
            false,
        );
        assert_eq!((chained.count(DriftEventKind::DirectionChange), chained.stats().transitions), (1, 1));
        assert_eq!(chained.first(DriftEventKind::DirectionChange).multiplier, 1.375);
        assert_eq!(chained.stats().chains_banked, 1, "one chain, not two separate drifts");
        assert_eq!(chained.first(DriftEventKind::ChainBanked).value, 2.0);

        // With 2.5 s in between: two chains, no bonus, so fewer points.
        let apart = ride_full(
            &[
                (2.0, 40.0, 40.0, 80.0, 0.8, 0.0),
                (2.5, 0.0, 0.0, 80.0, 0.8, 0.0),
                (2.0, -40.0, -40.0, 80.0, 0.8, 0.0),
                (3.0, 0.0, 0.0, 80.0, 0.5, 0.0),
            ],
            |_| DriftProximity::NONE,
            None,
            false,
        );
        assert_eq!((apart.stats().chains_banked, apart.stats().transitions), (2, 0));
        assert!(apart.stats().total_points < chained.stats().total_points);
    }

    #[test]
    fn a_spin_in_the_middle_of_the_chain_loses_everything_once() {
        // A real spin: staying sideways while the speed falls away. The angle stays until the car practically stands
        // still - that is what telemetry of a spin looks like too.
        let r = ride(&[
            (2.0, 40.0, 40.0, 80.0, 0.8, 0.0),
            (0.5, 40.0, 170.0, 60.0, 0.8, 0.0),
            (1.5, 170.0, 170.0, 15.0, 0.0, 0.0),
            (2.0, 0.0, 0.0, 0.0, 0.0, 0.0),
        ]);
        assert_eq!((r.stats().total_points, r.stats().chains_lost), (0.0, 1));
        assert_eq!((r.stats().spins, r.count(DriftEventKind::ChainLostSpin)), (1, 1));
        assert!(r.stats().points_lost > 0.0);
    }

    #[test]
    fn a_touch_without_losing_speed_keeps_the_chain_and_gives_style_points() {
        // A value that stays (as AMS2 leaves it) counts only once.
        let r = ride(&[
            (2.0, 40.0, 40.0, 80.0, 0.8, 0.0),
            (0.05, 40.0, 40.0, 80.0, 0.8, 900.0),
            (3.0, 40.0, 40.0, 80.0, 0.8, 900.0),
            (3.0, 0.0, 0.0, 80.0, 0.5, 900.0),
        ]);
        assert_eq!((r.count(DriftEventKind::ChainLostHit), r.stats().hits), (0, 1));
        assert_eq!(r.stats().clean_touches, 1);
        assert_eq!(r.first(DriftEventKind::Contact).value, DriftScorer::CLEAN_TOUCH_POINTS);
        assert_eq!(r.stats().chains_banked, 1);

        // An old collision value already there at the start (AMS2 after an earlier blow): no false blow.
        let r = ride(&[(3.0, 40.0, 40.0, 80.0, 0.8, 1200.0), (3.0, 0.0, 0.0, 80.0, 0.5, 1200.0)]);
        assert_eq!((r.stats().hits, r.stats().chains_banked), (0, 1));
    }

    #[test]
    fn the_multiplier_stops_at_five_and_the_points_stay_under_the_ceiling() {
        let mut parts: Vec<Part> = Vec::new();
        for i in 0..30 {
            let sign = if i % 2 == 0 { 1.0 } else { -1.0 };
            parts.push((1.2, 45.0 * sign, 45.0 * sign, 200.0, 1.0, 0.0));
            parts.push((0.3, 45.0 * sign, -45.0 * sign, 200.0, 1.0, 0.0));
        }
        parts.push((3.0, 0.0, 0.0, 200.0, 0.5, 0.0));
        let r = ride_full(&parts, |_| DriftProximity::NONE, None, false);
        let top = r
            .events
            .iter()
            .filter(|e| matches!(e.kind, DriftEventKind::Transition | DriftEventKind::DirectionChange))
            .map(|e| e.multiplier)
            .fold(0.0f32, f32::max);
        assert_eq!(top, DriftScorer::MAX_MULTIPLIER);
        assert_eq!(DriftScorer::MAX_POINTS_PER_SECOND, 1000.0);
        let per_second = r.stats().total_points / r.stats().drift_seconds;
        assert!(per_second <= DriftScorer::MAX_POINTS_PER_SECOND, "{per_second}");
    }

    #[test]
    fn coaching_moments_throttle_lifted_and_too_little_or_too_much_angle() {
        let r = ride_full(
            &[(1.0, 40.0, 40.0, 80.0, 0.8, 0.0), (1.0, 40.0, 40.0, 80.0, 0.0, 0.0), (3.0, 0.0, 0.0, 80.0, 0.5, 0.0)],
            |_| DriftProximity::NONE,
            None,
            false,
        );
        assert_eq!(r.count(DriftEventKind::ThrottleLifted), 1);

        let shallow = ride_full(
            &[(2.0, 15.0, 15.0, 80.0, 0.8, 0.0), (3.0, 0.0, 0.0, 80.0, 0.5, 0.0)],
            |_| DriftProximity::NONE,
            None,
            false,
        );
        let deep = ride_full(
            &[(2.0, 85.0, 85.0, 80.0, 0.8, 0.0), (3.0, 0.0, 0.0, 80.0, 0.5, 0.0)],
            |_| DriftProximity::NONE,
            None,
            false,
        );
        assert_eq!(shallow.count(DriftEventKind::AngleTooShallow), 1);
        assert!((shallow.first(DriftEventKind::AngleTooShallow).value - 15.0).abs() < 0.001);
        assert_eq!(deep.count(DriftEventKind::AngleTooDeep), 1);
    }

    #[test]
    fn slowing_under_twenty_banks_and_finish_banks_a_running_chain() {
        let r = ride_full(
            &[(2.0, 40.0, 40.0, 60.0, 0.8, 0.0), (1.0, 40.0, 40.0, 15.0, 0.2, 0.0)],
            |_| DriftProximity::NONE,
            None,
            false,
        );
        assert_eq!((r.stats().chains_banked, r.scorer.phase()), (1, DriftState::Idle));

        let mut r = ride_full(&[(2.0, 40.0, 40.0, 80.0, 0.8, 0.0)], |_| DriftProximity::NONE, None, false);
        assert_eq!(r.stats().total_points, 0.0, "nothing banked yet during the drift");
        assert_eq!(r.scorer.phase(), DriftState::Drifting);
        assert!(r.scorer.chain_points() > 0.0 && r.scorer.chain_drifts() == 1 && r.scorer.multiplier() == 1.0);
        assert_eq!(r.scorer.slip_angle_deg(), 40.0);
        r.scorer.finish();
        assert!(r.stats().total_points > 0.0 && r.stats().chains_banked == 1);
    }

    #[test]
    fn a_wall_is_a_blow_without_a_collision_value_and_hard_braking_is_not() {
        let (mut scorer, events) = listening_scorer();
        for _ in 0..60 {
            scorer.update(DT, 40.0, 90.0, 0.8, 0.0, DriftProximity::NONE, None); // sideways at 90 km/h
        }
        scorer.update(DT, 40.0, 30.0, 0.0, 0.0, DriftProximity::NONE, None); // blow: 90 -> 30 km/h
        let r = done(scorer, events, true);
        assert_eq!((r.count(DriftEventKind::ChainLostHit), r.stats().hits), (1, 1));
        assert_eq!(r.stats().total_points, 0.0);

        // 100 -> 60 km/h in half a second (2.3 g) is braking.
        let r = ride_full(
            &[(2.0, 40.0, 40.0, 100.0, 0.8, 0.0), (0.5, 40.0, 40.0, 60.0, 0.0, 0.0), (3.0, 0.0, 0.0, 55.0, 0.5, 0.0)],
            |_| DriftProximity::NONE,
            None,
            false,
        );
        assert_eq!((r.count(DriftEventKind::ChainLostHit), r.stats().hits), (0, 0));
    }

    #[test]
    fn slip_angle_from_telemetry() {
        // AMS2 axes: +x left, +z backwards.
        let slip = |x: f32, z: f32| {
            DriftScorer::compute_slip_angle_deg(&TelemetryData { local_velocity: [x, 0.0, z], ..Default::default() })
        };
        assert!((slip(5.0, -20.0) - 14.04).abs() < 0.1, "sliding to the left is positive");
        assert!((slip(-5.0, -20.0) + 14.04).abs() < 0.1, "sliding to the right is negative");
        assert!((slip(0.0, 20.0) - 180.0).abs() < 0.1, "sliding backwards is 180 degrees");
        assert_eq!(slip(1.0, -1.0), 0.0, "standing still: no angle");
    }

    #[test]
    fn update_from_telemetry_uses_slip_speed_throttle_and_collision() {
        let (mut scorer, events) = listening_scorer();
        // 20 m/s forward and 16.782 to the left is 40 degrees of slip at 94 km/h.
        let t = TelemetryData { local_velocity: [16.782, 0.0, -20.0], speed: 26.1, throttle: 0.8, ..Default::default() };
        for _ in 0..40 {
            scorer.update_telemetry(&t, DT, DriftProximity::NONE, None);
        }
        assert_eq!(scorer.phase(), DriftState::Drifting);
        assert!((scorer.slip_angle_deg() - 40.0).abs() < 0.01);
        let r = done(scorer, events, true);
        assert_eq!(r.stats().chains_banked, 1);
        assert!((r.stats().max_speed_kmh - 93.96).abs() < 0.01);
    }

    #[test]
    fn angle_factor() {
        assert_eq!(DriftScorer::angle_factor(10.0), 0.0);
        assert_eq!(DriftScorer::angle_factor(12.0), 0.3);
        assert_eq!(DriftScorer::angle_factor(40.0), 1.0);
        assert_eq!(DriftScorer::angle_factor(90.0), 0.5);
        assert_eq!(DriftScorer::angle_factor(110.0), 0.0);
        assert_eq!(DriftScorer::angle_factor(150.0), 0.0);
        let seventy = DriftScorer::angle_factor(70.0);
        assert!(seventy > 0.7 && seventy < 0.8);
    }

    #[test]
    fn briefly_past_the_extreme_angle_is_no_spin_but_hanging_there_is() {
        let r = ride(&[
            (2.0, 40.0, 40.0, 80.0, 0.8, 0.0),
            (0.4, 40.0, 130.0, 75.0, 0.8, 0.0),
            (0.4, 130.0, 40.0, 70.0, 0.8, 0.0),
            (2.0, 40.0, 40.0, 70.0, 0.8, 0.0),
            (3.0, 2.0, 2.0, 70.0, 0.5, 0.0),
        ]);
        assert_eq!((r.stats().spins, r.count(DriftEventKind::ChainLostSpin)), (0, 0));
        assert!(r.stats().chains_banked == 1 && r.stats().total_points > 0.0);

        // Longer than 1.5 s sideways is a spin, also at speed.
        let r = ride(&[
            (2.0, 40.0, 40.0, 80.0, 0.8, 0.0),
            (0.3, 40.0, 150.0, 75.0, 0.8, 0.0),
            (2.0, 150.0, 150.0, 70.0, 0.8, 0.0),
            (2.0, 0.0, 0.0, 60.0, 0.5, 0.0),
        ]);
        assert_eq!((r.stats().spins, r.count(DriftEventKind::ChainLostSpin)), (1, 1));
    }

    #[test]
    fn a_whole_turn_out_at_speed_is_a_360_and_without_speed_it_is_not() {
        let r = ride(&[
            (2.0, 40.0, 40.0, 80.0, 0.8, 0.0),
            (1.2, 40.0, 400.0, 70.0, 0.8, 0.0),
            (1.5, 40.0, 40.0, 70.0, 0.8, 0.0),
            (3.0, 2.0, 2.0, 70.0, 0.5, 0.0),
        ]);
        assert_eq!((r.count(DriftEventKind::Full360), r.stats().full_360s), (1, 1));
        assert_eq!(r.first(DriftEventKind::Full360).value, 1.0);
        assert_eq!((r.stats().spins, r.stats().chains_lost), (0, 0));
        assert!(r.stats().bonus_points >= 500.0);
        assert_eq!(r.count(DriftEventKind::AngleTooDeep), 0, "after a 360 no 'too much angle'");

        // All the way round, but the speed is gone: you have to drive away with it.
        let r = ride(&[(2.0, 40.0, 40.0, 80.0, 0.8, 0.0), (1.5, 40.0, 400.0, 30.0, 0.8, 0.0), (2.0, 40.0, 40.0, 25.0, 0.0, 0.0)]);
        assert_eq!((r.count(DriftEventKind::Full360), r.stats().full_360s), (0, 0));
        assert_eq!(r.stats().bonus_points, 0.0);
    }

    const NEAT: [Part; 2] = [(3.0, 40.0, 40.0, 80.0, 0.8, 0.0), (3.0, 2.0, 2.0, 80.0, 0.5, 0.0)];

    #[test]
    fn close_along_a_wall_gives_a_bonus_inside_the_total() {
        let plain = ride(&NEAT);
        assert!(plain.stats().bonus_points == 0.0 && plain.stats().near_misses == 0 && plain.stats().closest_wall.is_nan());
        let plain_points = plain.stats().total_points;

        // The same drift 0.7 m from a wall: a quarter on top.
        let r = ride_prox(|_| wall(0.7), &NEAT);
        let expected_bonus = plain_points * 0.25;
        assert!((r.stats().bonus_points - expected_bonus).abs() < 8.0, "{}", r.stats().bonus_points);
        assert!((r.stats().total_points - (plain_points + r.stats().bonus_points)).abs() < 1.0);
        assert!((r.stats().closest_wall - 0.7).abs() < 0.01);
        assert_eq!(r.stats().near_misses, 0, "0.7 m is tight but no near miss yet");
    }

    #[test]
    fn near_misses() {
        let long: [Part; 2] = [(4.0, 40.0, 40.0, 80.0, 0.8, 0.0), (3.0, 2.0, 2.0, 80.0, 0.5, 0.0)];
        let passing = |closest: f32| {
            move |t: f32| wall(if t < 1.5 { 5.0 } else if t < 2.0 { closest } else { 3.0 })
        };

        // Brushing past the wall and away from it again.
        let r = ride_prox(passing(0.3), &long);
        assert_eq!((r.stats().near_misses, r.count(DriftEventKind::NearMiss)), (1, 1));
        assert!((r.first(DriftEventKind::NearMiss).value - 0.3).abs() < 0.01);
        assert!(r.stats().bonus_points > 100.0);

        // Too slow along the wall (30 km/h): none.
        let slow: [Part; 2] = [(4.0, 40.0, 40.0, 30.0, 0.8, 0.0), (3.0, 2.0, 2.0, 30.0, 0.5, 0.0)];
        let r = ride_prox(passing(0.3), &slow);
        assert_eq!((r.stats().near_misses, r.count(DriftEventKind::NearMiss)), (0, 0));

        // 0.00 m is the wall touched (8 October in AC and BeamNG): none.
        let r = ride_prox(passing(0.0), &long);
        assert_eq!((r.stats().near_misses, r.count(DriftEventKind::NearMiss)), (0, 0));

        // A near miss that ends against the wall: 0.4 s right along the wall, then the blow, then straight on.
        let r = ride_prox(
            |t| wall(if t < 1.5 { 5.0 } else if t < 2.1 { 0.3 } else { 3.0 }),
            &[
                (1.5, 40.0, 40.0, 80.0, 0.8, 0.0),
                (0.4, 40.0, 40.0, 80.0, 0.8, 0.0),
                (0.2, 40.0, 40.0, 80.0, 0.8, 1200.0),
                (3.0, 0.0, 0.0, 80.0, 0.5, 1200.0),
            ],
        );
        assert_eq!(r.count(DriftEventKind::ChainLostHit), 0, "the touch without loss of speed keeps the chain");
        assert_eq!((r.stats().near_misses, r.count(DriftEventKind::NearMiss)), (0, 0), "hit is not missed");
    }

    #[test]
    fn tandem() {
        let long: [Part; 2] = [(4.0, 40.0, 40.0, 80.0, 0.8, 0.0), (3.0, 2.0, 2.0, 80.0, 0.5, 0.0)];
        let r = ride_prox(|_| other(2.0, 35.0), &long);
        assert_eq!(r.count(DriftEventKind::Tandem), 1);
        assert_eq!(r.first(DriftEventKind::Tandem).value, 2.0);
        assert!(r.stats().tandem_seconds > 3.0 && (r.stats().closest_tandem_gap - 2.0).abs() < 0.01);
        // 0.6 x (8 - 2) / (8 - 1) = 0.514 on top.
        let base = r.stats().total_points - r.stats().bonus_points;
        assert!((r.stats().bonus_points - base * 0.514).abs() < 12.0, "{} on {base}", r.stats().bonus_points);

        // Behind someone who just drives straight on is no tandem.
        let r = ride_prox(|_| other(2.0, 2.0), &long);
        assert!(r.count(DriftEventKind::Tandem) == 0 && r.stats().tandem_seconds == 0.0 && r.stats().bonus_points == 0.0);

        // Too far away (10 m) is none either.
        let r = ride_prox(|_| other(10.0, 35.0), &long);
        assert!(r.count(DriftEventKind::Tandem) == 0 && r.stats().bonus_points == 0.0);
    }

    // ─── damage per part (BeamNG, PCB3) ──────────────────────────────────

    #[test]
    fn a_bumper_off_during_the_chain_gives_a_lot_and_does_not_cost_the_chain() {
        let r = ride_damage(
            |t| if t < 1.5 { dmg(0.0, 0, 0.0, 0) } else { dmg(0.04, 1, 0.0, 0) },
            &[
                (1.5, 40.0, 40.0, 80.0, 0.8, 0.0),
                (0.05, 40.0, 40.0, 78.0, 0.8, 900.0),
                (2.0, 40.0, 40.0, 78.0, 0.8, 900.0),
                (3.0, 2.0, 2.0, 78.0, 0.5, 900.0),
            ],
        );
        assert_eq!((r.count(DriftEventKind::PartLost), r.stats().parts_lost), (1, 1));
        let lost = r.first(DriftEventKind::PartLost);
        assert_eq!((lost.value, lost.text.as_deref()), (1.0, Some("Front Bumper")));
        assert_eq!((r.count(DriftEventKind::ChainLostHit), r.stats().chains_banked), (0, 1));
        assert!(r.stats().damage_points >= DriftScorer::PART_LOST_POINTS && r.stats().bonus_points >= r.stats().damage_points);
        assert_eq!((r.stats().hits, r.count(DriftEventKind::Contact)), (1, 1));
        assert_eq!(r.stats().clean_touches, 1);
        assert!(r.stats().bonus_points >= r.stats().damage_points + DriftScorer::CLEAN_TOUCH_POINTS);
    }

    #[test]
    fn a_wheel_out_of_line_or_a_flat_tyre_is_a_crash() {
        let r = ride_damage(
            |t| if t < 1.5 { dmg(0.0, 0, 0.0, 0) } else { dmg(0.05, 0, 0.25, 0) },
            &[
                (1.5, 40.0, 40.0, 80.0, 0.8, 0.0),
                (0.05, 40.0, 40.0, 78.0, 0.8, 900.0),
                (2.0, 40.0, 40.0, 70.0, 0.8, 900.0),
                (3.0, 2.0, 2.0, 70.0, 0.5, 900.0),
            ],
        );
        assert_eq!((r.count(DriftEventKind::ChainLostCrash), r.stats().crashes), (1, 1));
        assert_eq!((r.stats().chains_lost, r.count(DriftEventKind::ChainLostHit)), (1, 0));

        let r = ride_damage(|t| if t < 1.5 { dmg(0.0, 0, 0.0, 0) } else { dmg(0.0, 0, 0.0, 1) }, &NEAT);
        assert_eq!(r.count(DriftEventKind::ChainLostCrash), 1);
    }

    #[test]
    fn damage_from_before_the_chain_and_a_repair_do_not_count() {
        // A crooked wheel already at the start: the chain is just banked.
        let r = ride_damage(|_| dmg(0.1, 2, 0.5, 1), &NEAT);
        assert_eq!((r.stats().crashes, r.stats().chains_banked, r.stats().parts_lost), (0, 1, 0));

        // After a reset in the game (damage back to zero) no negative points and no false crash.
        let r = ride_damage(
            |t| if t < 1.0 { dmg(0.3, 3, 0.4, 0) } else { dmg(0.0, 0, 0.0, 0) },
            &[(1.0, 0.0, 0.0, 0.0, 0.0, 0.0), (3.0, 40.0, 40.0, 80.0, 0.8, 0.0), (3.0, 2.0, 2.0, 80.0, 0.5, 0.0)],
        );
        assert_eq!((r.stats().crashes, r.stats().damage_points, r.stats().chains_banked), (0, 0.0, 1));
    }

    #[test]
    fn a_hard_blow_with_damage_data_still_loses_the_chain() {
        // 90 -> 30 km/h, also without broken wheels.
        let (mut scorer, events) = listening_scorer();
        let clean = dmg(0.0, 0, 0.0, 0);
        let dented = dmg(0.08, 0, 0.0, 0);
        for _ in 0..60 {
            scorer.update(DT, 40.0, 90.0, 0.8, 0.0, DriftProximity::NONE, Some(&clean));
        }
        scorer.update(DT, 40.0, 30.0, 0.0, 900.0, DriftProximity::NONE, Some(&dented));
        for _ in 0..20 {
            scorer.update(DT, 2.0, 30.0, 0.0, 900.0, DriftProximity::NONE, Some(&dented));
        }
        let r = done(scorer, events, true);
        assert_eq!(r.count(DriftEventKind::ChainLostHit), 1);
        assert_eq!((r.stats().total_points, r.stats().chains_lost), (0.0, 1));
    }

    #[test]
    fn a_touch_against_the_wall_with_damage_data_gives_a_few_damage_points() {
        // 80 -> 76 km/h: the chain stays.
        let r = ride_damage(
            |t| if t < 1.5 { dmg(0.0, 0, 0.0, 0) } else { dmg(0.02, 0, 0.0, 0) },
            &[
                (1.5, 40.0, 40.0, 80.0, 0.8, 0.0),
                (0.05, 40.0, 40.0, 76.0, 0.8, 700.0),
                (2.0, 40.0, 40.0, 76.0, 0.8, 700.0),
                (3.0, 2.0, 2.0, 76.0, 0.5, 700.0),
            ],
        );
        assert_eq!((r.stats().chains_banked, r.stats().chains_lost, r.count(DriftEventKind::Contact)), (1, 0, 1));
        // 0.02 of a car at 5000 points a car.
        assert!((r.stats().damage_points - 100.0).abs() < 0.01, "{}", r.stats().damage_points);
    }

    #[test]
    fn the_points_of_a_lost_part_go_with_a_lost_chain() {
        // Bumper off and after that a crash in the same chain.
        let r = ride_damage(
            |t| {
                if t < 1.5 {
                    dmg(0.0, 0, 0.0, 0)
                } else if t < 2.5 {
                    dmg(0.04, 1, 0.0, 0)
                } else {
                    dmg(0.06, 1, 0.25, 0)
                }
            },
            &[
                (1.5, 40.0, 40.0, 80.0, 0.8, 0.0),
                (0.05, 40.0, 40.0, 78.0, 0.8, 900.0),
                (1.5, 40.0, 40.0, 78.0, 0.8, 900.0),
                (3.0, 2.0, 2.0, 70.0, 0.5, 900.0),
            ],
        );
        assert_eq!((r.count(DriftEventKind::PartLost), r.count(DriftEventKind::ChainLostCrash)), (1, 1));
        // After the crash the car drifts on: a new chain, without new damage, so without bonus.
        assert_eq!(r.stats().chains_lost, 1);
        assert_eq!((r.stats().bonus_points, r.stats().damage_points, r.stats().parts_lost), (0.0, 0.0, 0));
    }

    #[test]
    fn a_blow_while_driving_straight_has_nothing_to_judge() {
        let r = ride_damage(
            |t| if t < 1.0 { dmg(0.0, 0, 0.0, 0) } else { dmg(0.02, 0, 0.0, 0) },
            &[(1.0, 0.0, 0.0, 80.0, 0.8, 0.0), (0.05, 0.0, 0.0, 76.0, 0.8, 900.0), (2.0, 0.0, 0.0, 76.0, 0.8, 900.0)],
        );
        assert_eq!((r.count(DriftEventKind::Contact), r.stats().chains_lost, r.stats().total_points), (0, 0, 0.0));
        assert_eq!(r.stats().hits, 1);
    }

    #[test]
    fn a_pause_is_not_driving_time_and_reset_clears_the_run() {
        let (mut scorer, _events) = listening_scorer();
        for _ in 0..40 {
            scorer.update(DT, 40.0, 80.0, 0.8, 0.0, DriftProximity::NONE, None);
        }
        let points = scorer.chain_points();
        scorer.update(0.0, 40.0, 80.0, 0.8, 0.0, DriftProximity::NONE, None);
        scorer.update(1.5, 40.0, 80.0, 0.8, 0.0, DriftProximity::NONE, None);
        assert_eq!(scorer.chain_points(), points);
        scorer.collision_threshold = 300.0;
        scorer.reset();
        assert_eq!((scorer.phase(), scorer.chain_points(), scorer.multiplier()), (DriftState::Idle, 0.0, 1.0));
        assert_eq!(scorer.stats().drift_seconds, 0.0);
        assert!(scorer.stats().closest_wall.is_nan() && scorer.stats().closest_tandem_gap.is_nan());
        assert_eq!(scorer.collision_threshold, 300.0);
    }

    #[test]
    fn kinds_print_their_csharp_names() {
        assert_eq!(format!("{:?}", DriftEventKind::Full360), "Full360");
        assert_eq!(format!("{:?}", DriftState::Linking), "Linking");
    }
}
