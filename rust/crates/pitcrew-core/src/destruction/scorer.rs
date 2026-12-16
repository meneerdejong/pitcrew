//! Port of `Destruction/DestructionScorer.cs`.

use super::{StuntFrame, Vec3};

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

fn normalize(v: Vec3, fallback: Vec3) -> Vec3 {
    let len = v.length();
    if len > 0.5 {
        v / len
    } else {
        fallback
    }
}

fn bit_count(v: i32) -> u32 {
    (v as u32).count_ones()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum Pose {
    #[default]
    None,
    Wheelie,
    NoseWheelie,
    TwoWheels,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum StuntEventKind {
    /// Ordinary jump, landed cleanly. Value = air time (s).
    Jump,
    /// Long or high in the air. Value = air time (s).
    BigAir,
    /// Value = number of flips backwards.
    Backflip,
    /// Value = number of flips forwards.
    Frontflip,
    /// Value = number of rolls around the length axis.
    BarrelRoll,
    /// 360 in the air. Value = how many.
    AirSpin,
    /// Value = duration (s).
    Wheelie,
    /// Value = duration (s).
    NoseWheelie,
    /// On two wheels on one side. Value = duration (s).
    TwoWheels,
    /// Value = how many this run.
    Donut,
    /// Almost over and yet back on four wheels. Value = how many this run.
    Save,
    /// Combo banked. Points = the combo, Value = number of stunts.
    ComboBanked,
    NewBestCombo,
    /// Combo lost. Points = what was lost.
    ComboLost,
    /// Came down on the roof or the side. Value = air time (s).
    CrashLanding,
    /// Rolled over and stayed there. Value = how many this run.
    Rollover,
    /// A body panel off. Value = how many, Text = name of the part.
    PartLost,
    /// Hit another car hard. Value = the damage of that collision: to the other (PCB6), or without PCB6 the blow in
    /// our own truck.
    Crush,
    /// Wrote off another car (PCB6). Points = the whole collision, Value = the damage to the other.
    Wreck,
}

#[derive(Debug, Clone, PartialEq)]
pub struct StuntEvent {
    pub kind: StuntEventKind,
    /// Points of this event (for stunts already times the multiplier).
    pub points: f32,
    /// Multiplier the stunt counted with.
    pub multiplier: f32,
    pub value: f32,
    pub text: Option<String>,
}

impl StuntEvent {
    fn new(kind: StuntEventKind, points: f32, multiplier: f32, value: f32) -> Self {
        Self { kind, points, multiplier, value, text: None }
    }
}

/// Statistics of one destruction run.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct DestructionRunStats {
    pub destruction_points: f32,
    pub style_points: f32,
    pub style_points_lost: f32,
    pub best_combo_points: f32,
    pub combos_banked: i32,
    pub combos_lost: i32,
    pub tricks: i32,
    pub jumps: i32,
    pub big_airs: i32,
    pub backflips: i32,
    pub frontflips: i32,
    pub barrel_rolls: i32,
    pub air_spins: i32,
    pub wheelies: i32,
    pub nose_wheelies: i32,
    pub two_wheels: i32,
    pub donuts: i32,
    pub saves: i32,
    pub crash_landings: i32,
    pub rollovers: i32,
    pub parts_lost: i32,
    /// Collisions in which another car took serious damage (or, without PCB6, was driven flat).
    pub crushes: i32,
    /// Damage other cars took from you (BeamNG's unit, PCB6).
    pub damage_dealt: f32,
    pub cars_wrecked: i32,
    pub longest_air_seconds: f32,
    pub highest_air_meters: f32,
    pub longest_jump_meters: f32,
    pub longest_pose_seconds: f32,
    pub max_destruction: f32,
    pub max_speed_kmh: f32,
    pub seconds: f32,
}

impl DestructionRunStats {
    pub fn total_points(&self) -> f32 {
        self.destruction_points + self.style_points
    }

    pub fn clear(&mut self) {
        *self = Self::default();
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
struct JumpResult {
    air: f32,
    height: f32,
    distance: f32,
    backflips: i32,
    frontflips: i32,
    rolls: i32,
    spins: i32,
    big: bool,
    points: f32,
}

/// What the C# `Event` subscribers get: the scorer as it stands at the moment of the event, and the event.
pub type StuntEventHandler = Box<dyn FnMut(&DestructionScorer, &StuntEvent)>;

/// Scores the destruction mode (monster trucks in BeamNG), apart from game, HUD and coach: frames go in
/// ([`StuntFrame`]), points, statistics and events come out.
///
/// Two scores:
///  - Destruction: wrecking that cannot be undone. How much of the truck is broken (by the value of the parts:
///    100% = 10,000 points), body panels that come off, rolling over, and above all what you do to other cars: their
///    damage while they touch you (BeamNG bridge PCB6, 0.2 point per unit) and 1,500 extra for a car that is written
///    off. An older bridge does not report that damage: then a blow with a vehicle within 1.5 m counts as driving it
///    flat (300 points). (2 October: the runs only counted the own truck, a crushed car gave 300 points.)
///  - Style: stunts, in a combo. A jump (from 0.5 s in the air: air time, height and distance) with flips backwards
///    or forwards, barrel rolls and 360s in the air; on the ground wheelies, nose wheelies, driving on two wheels on
///    one side, donuts, and a "save": almost over, and yet back on four wheels. Every stunt within 3 s of the
///    previous one raises the multiplier (+0.5, up to x5). The combo is banked when nothing happens for 3 s, and is
///    lost on a landing on the roof or the side or when the truck lies over.
///
/// In the air: no wheel touches the ground and the truck is in free fall (acceleration downwards). That way a truck
/// lying on its roof (no wheel contact either) is not "in the air". Rotations are computed exactly per frame from the
/// orientation (forward and up vector), in the axes of the truck: around the lateral axis is a flip (nose up =
/// backwards), around the length axis a roll, around the vertical axis a 360. A flip counts from 300 degrees: nobody
/// lands on exactly 360.
pub struct DestructionScorer {
    /// Damage energy in one frame from where it is a blow (J, as BeamNG reports it).
    pub collision_threshold: f32,

    stats: DestructionRunStats,
    handler: Option<StuntEventHandler>,

    damage_dealt_known: bool,
    destruction_meter: f32,
    combo_points: f32,
    combo_tricks: i32,
    combo_multiplier: f32,

    has_prev: bool,
    prev_sim_time: f32,
    prev_pos: Vec3,
    prev_vel: Vec3,
    prev_fwd: Vec3,
    prev_up: Vec3,
    prev_right: Vec3,
    accel_z: f32,

    no_contact: f32,
    in_air: bool,
    supported: f32,
    takeoff_pos: Vec3,
    air_max_z: f32,
    air_pitch: f32,
    air_roll: f32,
    air_yaw: f32,

    pose: Pose,
    pose_time: f32,
    pose_gap: f32,

    donut_yaw: f32,
    donut_drop: f32,

    near_roll: bool,
    near_roll_time: f32,
    over_time: f32,
    upright_time: f32,
    rolled_over: bool,

    combo_active: bool,
    combo_gap: f32,

    /// Destruction and parts lost of the previous frame's damage.
    prev_damage: Option<(f32, i32)>,
    crush_cooldown: f32,

    prev_dealt: f32,
    prev_wrecked: i32,
    // The running collision: damage to others, the points for it, cars written off, and when damage was last added
    // (game time).
    hit_damage: f32,
    hit_points: f32,
    hit_last_time: f32,
    hit_wrecks: i32,

    pending_jump: Option<JumpResult>,
}

impl Default for DestructionScorer {
    fn default() -> Self {
        Self {
            collision_threshold: 300.0,
            stats: DestructionRunStats::default(),
            handler: None,
            damage_dealt_known: false,
            destruction_meter: 0.0,
            combo_points: 0.0,
            combo_tricks: 0,
            combo_multiplier: 1.0,
            has_prev: false,
            prev_sim_time: 0.0,
            prev_pos: Vec3::ZERO,
            prev_vel: Vec3::ZERO,
            prev_fwd: Vec3::ZERO,
            prev_up: Vec3::ZERO,
            prev_right: Vec3::ZERO,
            accel_z: 0.0,
            no_contact: 0.0,
            in_air: false,
            supported: 0.0,
            takeoff_pos: Vec3::ZERO,
            air_max_z: 0.0,
            air_pitch: 0.0,
            air_roll: 0.0,
            air_yaw: 0.0,
            pose: Pose::None,
            pose_time: 0.0,
            pose_gap: 0.0,
            donut_yaw: 0.0,
            donut_drop: 0.0,
            near_roll: false,
            near_roll_time: 0.0,
            over_time: 0.0,
            upright_time: 0.0,
            rolled_over: false,
            combo_active: false,
            combo_gap: 0.0,
            prev_damage: None,
            crush_cooldown: 0.0,
            prev_dealt: f32::NAN,
            prev_wrecked: 0,
            hit_damage: 0.0,
            hit_points: 0.0,
            hit_last_time: 0.0,
            hit_wrecks: 0,
            pending_jump: None,
        }
    }
}

impl DestructionScorer {
    // ── air ──
    pub const AIR_DEBOUNCE_SECONDS: f32 = 0.12;
    /// Shorter in the air is a bump, not a jump.
    pub const MIN_AIR_SECONDS: f32 = 0.5;
    pub const AIR_POINTS_PER_SECOND: f32 = 150.0;
    pub const HEIGHT_POINTS_PER_METER: f32 = 40.0;
    pub const DISTANCE_POINTS_PER_METER: f32 = 4.0;
    pub const BIG_AIR_SECONDS: f32 = 1.5;
    pub const BIG_AIR_HEIGHT: f32 = 5.0;
    pub const FLIP_TOLERANCE_DEG: f32 = 60.0;
    pub const AIR_SPIN_TOLERANCE_DEG: f32 = 45.0;
    pub const BACKFLIP_POINTS: f32 = 1500.0;
    pub const FRONTFLIP_POINTS: f32 = 2000.0;
    pub const BARREL_ROLL_POINTS: f32 = 1200.0;
    pub const AIR_SPIN_POINTS: f32 = 800.0;
    /// Landed upright: the top points at least this far up (cos 53 degrees).
    pub const UPRIGHT_UP_Z: f32 = 0.6;
    // Free fall: the vertical acceleration is then around -9.8. Above that the truck is carried.
    const FREE_FALL_ACCEL: f32 = -5.0;
    const SUPPORTED_ACCEL: f32 = -3.0;
    const SUPPORTED_SECONDS: f32 = 0.3;

    // ── ground ──
    pub const POSE_MIN_SECONDS: f32 = 0.7;
    pub const POSE_GRACE_SECONDS: f32 = 0.2;
    pub const POSE_MIN_SPEED_KMH: f32 = 5.0;
    pub const WHEELIE_POINTS_PER_SECOND: f32 = 250.0;
    pub const NOSE_WHEELIE_POINTS_PER_SECOND: f32 = 350.0;
    pub const TWO_WHEELS_POINTS_PER_SECOND: f32 = 400.0;
    pub const DONUT_MIN_YAW_RATE_DEG: f32 = 120.0;
    pub const DONUT_DROP_YAW_RATE_DEG: f32 = 60.0;
    pub const DONUT_MIN_SPEED_KMH: f32 = 3.0;
    pub const DONUT_POINTS: f32 = 300.0;
    pub const SAVE_TILT_DEG: f32 = 60.0;
    pub const SAVE_RECOVER_TILT_DEG: f32 = 25.0;
    pub const SAVE_WINDOW_SECONDS: f32 = 4.0;
    pub const SAVE_POINTS: f32 = 500.0;
    pub const ROLLOVER_TILT_DEG: f32 = 100.0;
    pub const ROLLOVER_HOLD_SECONDS: f32 = 1.5;

    // ── combo ──
    pub const COMBO_GAP_SECONDS: f32 = 3.0;
    pub const COMBO_STEP: f32 = 0.5;
    pub const MAX_COMBO_MULTIPLIER: f32 = 5.0;

    // ── wrecking ──
    pub const DESTRUCTION_POINTS_PER_UNIT: f32 = 10000.0;
    pub const PART_LOST_POINTS: f32 = 400.0;
    pub const CRUSH_POINTS: f32 = 300.0;
    pub const CRUSH_GAP: f32 = 1.5;
    pub const CRUSH_MIN_SPEED_KMH: f32 = 10.0;
    pub const CRUSH_COOLDOWN_SECONDS: f32 = 1.0;
    pub const ROLLOVER_POINTS: f32 = 500.0;

    // ── damage to others (PCB6) ──
    /// Points per unit of damage another car takes from you. The unit is BeamNG's own (beamstate.damage): its
    /// traffic calls 500 serious damage, the delivery missions turn red from 5,000. A car with 50,000 damage (flat)
    /// is then 10,000 points, as much as wrecking your own truck completely.
    pub const DEALT_POINTS_PER_DAMAGE: f32 = 0.2;
    /// This much damage to others in one collision is a hit that comes on the screen and to Jack.
    pub const HIT_MIN_DAMAGE: f32 = 1000.0;
    /// This long without new damage to others: the collision is over.
    pub const HIT_SETTLE_SECONDS: f32 = 0.6;
    pub const WRECK_POINTS: f32 = 1500.0;

    pub fn new() -> Self {
        Self::default()
    }

    /// The one subscriber of the C# `Event`: called at the moment an event happens, with the scorer as it then is.
    /// `None` removes it.
    pub fn set_event_handler(&mut self, handler: Option<StuntEventHandler>) {
        self.handler = handler;
    }

    pub fn stats(&self) -> &DestructionRunStats {
        &self.stats
    }

    /// Does the game report the damage you do to others (PCB6)? If not, driving flat at a distance counts.
    pub fn damage_dealt_known(&self) -> bool {
        self.damage_dealt_known
    }

    /// How much of the truck is broken (0..1), from the last frame.
    pub fn destruction_meter(&self) -> f32 {
        self.destruction_meter
    }
    pub fn in_air(&self) -> bool {
        self.in_air
    }
    pub fn combo_active(&self) -> bool {
        self.combo_active
    }
    pub fn combo_points(&self) -> f32 {
        self.combo_points
    }
    pub fn combo_tricks(&self) -> i32 {
        self.combo_tricks
    }
    pub fn combo_multiplier(&self) -> f32 {
        self.combo_multiplier
    }
    /// How long the truck has been in the air now (s), 0 on the ground.
    pub fn air_time(&self) -> f32 {
        if self.in_air {
            self.no_contact
        } else {
            0.0
        }
    }
    /// How much time is left for the next stunt before the combo is banked (0..1).
    pub fn combo_time_left(&self) -> f32 {
        if self.combo_active {
            (1.0 - self.combo_gap / Self::COMBO_GAP_SECONDS).clamp(0.0, 1.0)
        } else {
            0.0
        }
    }

    pub fn reset(&mut self) {
        self.stats.clear();
        self.has_prev = false;
        self.destruction_meter = 0.0;
        self.prev_damage = None;
        self.crush_cooldown = 0.0;
        self.damage_dealt_known = false;
        self.prev_dealt = f32::NAN;
        self.prev_wrecked = 0;
        self.hit_damage = 0.0;
        self.hit_points = 0.0;
        self.hit_last_time = 0.0;
        self.hit_wrecks = 0;
        self.clear_combo();
        self.reset_motion();
    }

    /// Processes one frame. The time comes from the frame itself: duplicate frames do not count.
    pub fn update(&mut self, f: &StuntFrame) {
        self.track_damage(f);
        self.track_dealt(f);

        if !self.has_prev {
            self.remember(f);
            return;
        }
        let dt = f.sim_time - self.prev_sim_time;
        if dt == 0.0 {
            return; // the same packet once more
        }
        if dt < 0.0 || dt > 0.5 {
            // Vehicle reset (game time starts again) or a hitch: what was running is over.
            self.reset_motion();
            self.remember(f);
            return;
        }

        let forward = normalize(f.forward, self.prev_fwd);
        let up = normalize(f.up, self.prev_up);
        let right = normalize(forward.cross(up), self.prev_right);
        let rotation = Self::rotation_deg(self.prev_right, self.prev_fwd, self.prev_up, right, forward, up);
        let pitch = rotation.dot(right); // + = nose up (backwards)
        let roll = rotation.dot(forward);
        let yaw = rotation.dot(up);
        let speed_kmh = f.velocity.length() * 3.6;
        let tilt_deg = up.z.clamp(-1.0, 1.0).acos() * 180.0 / std::f32::consts::PI;
        let accel_z = (f.velocity.z - self.prev_vel.z) / dt;
        self.accel_z += (accel_z - self.accel_z) * 0.5;
        self.crush_cooldown = max(0.0, self.crush_cooldown - dt);

        self.track_crush(f, speed_kmh);
        self.track_tilt(dt, tilt_deg);

        if f.wheel_contact_known {
            let c = f.wheel_contact;
            if c == 0 {
                self.track_air(dt, f, pitch, roll, yaw);
            } else {
                if self.in_air {
                    self.land(f, up, true);
                }
                self.clear_air();
                self.track_pose(dt, c, speed_kmh);
                self.track_donut(dt, c, speed_kmh, yaw);
                self.track_save(c, tilt_deg);
            }
        }

        if self.combo_active && !self.in_air && self.pose == Pose::None && self.pending_jump.is_none() {
            self.combo_gap += dt;
            if self.combo_gap >= Self::COMBO_GAP_SECONDS {
                self.bank_combo();
            }
        }

        self.stats.max_speed_kmh = max(self.stats.max_speed_kmh, speed_kmh);
        self.stats.seconds += dt;
        self.remember(f);
    }

    /// Rounds off the run: a running stunt and combo are still banked.
    pub fn finish(&mut self) -> &DestructionRunStats {
        self.end_hit();
        self.end_pose();
        if self.combo_active {
            self.bank_combo();
        }
        &self.stats
    }

    // ─── wrecking ─────────────────────────────────────────────────────────

    fn track_damage(&mut self, f: &StuntFrame) {
        let d = &f.damage;
        self.destruction_meter = d.destruction;
        self.stats.max_destruction = max(self.stats.max_destruction, d.destruction);
        let prev = self.prev_damage;
        self.prev_damage = Some((d.destruction, d.parts_lost));
        let Some((prev_destruction, prev_parts_lost)) = prev else { return };
        // After a reset (repair) the count starts from the new state; that is no minus.
        let rise = d.destruction - prev_destruction;
        if rise > 0.0 {
            self.add_destruction(rise * Self::DESTRUCTION_POINTS_PER_UNIT);
        }
        let lost = d.parts_lost - prev_parts_lost;
        if lost > 0 {
            self.stats.parts_lost += lost;
            let points = self.add_destruction(lost as f32 * Self::PART_LOST_POINTS);
            self.raise(StuntEvent {
                kind: StuntEventKind::PartLost,
                points,
                multiplier: 1.0,
                value: lost as f32,
                text: Some(d.last_lost_part.clone()),
            });
        }
    }

    /// What other cars took in damage from us (PCB6): the points run up at once, the event comes when the collision
    /// is over ([`HIT_SETTLE_SECONDS`](Self::HIT_SETTLE_SECONDS) without new damage), with the damage of that whole
    /// collision.
    fn track_dealt(&mut self, f: &StuntFrame) {
        if f.damage_dealt.is_nan() {
            return;
        }
        self.damage_dealt_known = true;
        if self.hit_damage > 0.0
            && (f.sim_time - self.hit_last_time >= Self::HIT_SETTLE_SECONDS || f.sim_time < self.hit_last_time)
        {
            self.end_hit();
        }

        let prev_dealt = self.prev_dealt;
        let prev_wrecked = self.prev_wrecked;
        self.prev_dealt = f.damage_dealt;
        self.prev_wrecked = f.cars_wrecked;
        // First frame, or the count started again (another car, the mod reloaded): count from here.
        if prev_dealt.is_nan() || f.damage_dealt < prev_dealt {
            return;
        }

        let rise = f.damage_dealt - prev_dealt;
        if rise > 0.0 {
            self.stats.damage_dealt += rise;
            self.hit_points += self.add_destruction(rise * Self::DEALT_POINTS_PER_DAMAGE);
            self.hit_damage += rise;
            self.hit_last_time = f.sim_time;
        }
        let wrecked = f.cars_wrecked - prev_wrecked;
        if wrecked > 0 {
            self.stats.cars_wrecked += wrecked;
            self.hit_points += self.add_destruction(wrecked as f32 * Self::WRECK_POINTS);
            self.hit_wrecks += wrecked;
            self.hit_last_time = f.sim_time;
        }
    }

    /// A collision is over: a car written off, or a serious blow to the other, comes as an event.
    fn end_hit(&mut self) {
        if self.hit_wrecks > 0 {
            self.stats.crushes += 1;
            self.raise(StuntEvent::new(StuntEventKind::Wreck, self.hit_points, 1.0, self.hit_damage));
        } else if self.hit_damage >= Self::HIT_MIN_DAMAGE {
            self.stats.crushes += 1;
            self.raise(StuntEvent::new(StuntEventKind::Crush, self.hit_points, 1.0, self.hit_damage));
        }
        self.hit_damage = 0.0;
        self.hit_points = 0.0;
        self.hit_wrecks = 0;
    }

    /// Without PCB6: a blow with a vehicle close by is driving it flat.
    fn track_crush(&mut self, f: &StuntFrame, speed_kmh: f32) {
        if self.damage_dealt_known {
            return;
        }
        if self.crush_cooldown > 0.0 || f.collision_magnitude < self.collision_threshold {
            return;
        }
        if f.other_gap.is_nan() || f.other_gap > Self::CRUSH_GAP || speed_kmh < Self::CRUSH_MIN_SPEED_KMH {
            return;
        }
        self.crush_cooldown = Self::CRUSH_COOLDOWN_SECONDS;
        self.stats.crushes += 1;
        let points = self.add_destruction(Self::CRUSH_POINTS);
        self.raise(StuntEvent::new(StuntEventKind::Crush, points, 1.0, f.collision_magnitude));
    }

    fn add_destruction(&mut self, points: f32) -> f32 {
        self.stats.destruction_points += points;
        points
    }

    // ─── air ──────────────────────────────────────────────────────────────

    fn track_air(&mut self, dt: f32, f: &StuntFrame, pitch: f32, roll: f32, yaw: f32) {
        if self.no_contact == 0.0 {
            // Just off the ground: from here distance, height and rotation count.
            self.takeoff_pos = self.prev_pos;
            self.air_max_z = max(self.prev_pos.z, f.position.z);
            self.end_pose();
        }
        self.no_contact += dt;
        self.air_pitch += pitch;
        self.air_roll += roll;
        self.air_yaw += yaw;
        self.air_max_z = max(self.air_max_z, f.position.z);

        if !self.in_air && self.no_contact >= Self::AIR_DEBOUNCE_SECONDS && self.accel_z < Self::FREE_FALL_ACCEL {
            self.in_air = true;
        }

        if self.in_air {
            // Carried without wheels: came down on the roof or the side.
            self.supported = if self.accel_z > Self::SUPPORTED_ACCEL && f.velocity.z.abs() < 1.5 {
                self.supported + dt
            } else {
                0.0
            };
            if self.supported >= Self::SUPPORTED_SECONDS {
                self.land(f, normalize(f.up, self.prev_up), false);
                self.in_air = false;
                // If it stays lying like that, that is no new jump: only again after wheel contact.
                self.no_contact = f32::INFINITY;
            }
        }
    }

    fn land(&mut self, f: &StuntFrame, up: Vec3, on_wheels: bool) {
        let air = if self.no_contact.is_infinite() { 0.0 } else { self.no_contact };
        let (mut backflips, mut frontflips) = (0, 0);
        let flips = ((self.air_pitch.abs() + Self::FLIP_TOLERANCE_DEG) / 360.0) as i32;
        if self.air_pitch > 0.0 {
            backflips = flips;
        } else {
            frontflips = flips;
        }
        let rolls = ((self.air_roll.abs() + Self::FLIP_TOLERANCE_DEG) / 360.0) as i32;
        let spins = ((self.air_yaw.abs() + Self::AIR_SPIN_TOLERANCE_DEG) / 360.0) as i32;
        let tricks = flips + rolls + spins > 0;
        if air < Self::MIN_AIR_SECONDS && !tricks {
            return;
        }

        if !on_wheels {
            self.crash_landing(air);
            return;
        }

        let height = max(0.0, self.air_max_z - self.takeoff_pos.z);
        let (flat_x, flat_y) = (f.position.x - self.takeoff_pos.x, f.position.y - self.takeoff_pos.y);
        let distance = (flat_x * flat_x + flat_y * flat_y).sqrt();
        let big = air >= Self::BIG_AIR_SECONDS || height >= Self::BIG_AIR_HEIGHT;
        let points = Self::AIR_POINTS_PER_SECOND * air
            + Self::HEIGHT_POINTS_PER_METER * height
            + Self::DISTANCE_POINTS_PER_METER * distance
            + backflips as f32 * Self::BACKFLIP_POINTS
            + frontflips as f32 * Self::FRONTFLIP_POINTS
            + rolls as f32 * Self::BARREL_ROLL_POINTS
            + spins as f32 * Self::AIR_SPIN_POINTS;
        let jump = JumpResult { air, height, distance, backflips, frontflips, rolls, spins, big, points };

        if up.z >= Self::UPRIGHT_UP_Z {
            self.award_jump(jump);
            return;
        }
        // Came down crooked on the wheels: only when it stands upright again does the jump count (and is it a
        // save); if it goes over, it is a crash.
        self.pending_jump = Some(jump);
        self.near_roll = true;
        self.near_roll_time = 0.0;
    }

    fn award_jump(&mut self, j: JumpResult) {
        self.stats.jumps += 1;
        if j.big {
            self.stats.big_airs += 1;
        }
        self.stats.backflips += j.backflips;
        self.stats.frontflips += j.frontflips;
        self.stats.barrel_rolls += j.rolls;
        self.stats.air_spins += j.spins;
        self.stats.longest_air_seconds = max(self.stats.longest_air_seconds, j.air);
        self.stats.highest_air_meters = max(self.stats.highest_air_meters, j.height);
        self.stats.longest_jump_meters = max(self.stats.longest_jump_meters, j.distance);

        // One event per jump, with the most striking stunt as the headline.
        let (kind, value) = if j.frontflips > 0 {
            (StuntEventKind::Frontflip, j.frontflips)
        } else if j.backflips > 0 {
            (StuntEventKind::Backflip, j.backflips)
        } else if j.rolls > 0 {
            (StuntEventKind::BarrelRoll, j.rolls)
        } else if j.spins > 0 {
            (StuntEventKind::AirSpin, j.spins)
        } else if j.big {
            (StuntEventKind::BigAir, 0)
        } else {
            (StuntEventKind::Jump, 0)
        };
        self.add_trick(kind, j.points, if value > 0 { value as f32 } else { j.air });
    }

    fn crash_landing(&mut self, air: f32) {
        self.pending_jump = None;
        self.stats.crash_landings += 1;
        self.raise(StuntEvent::new(StuntEventKind::CrashLanding, 0.0, self.combo_multiplier, air));
        if self.combo_active {
            self.lose_combo();
        }
    }

    fn clear_air(&mut self) {
        self.no_contact = 0.0;
        self.in_air = false;
        self.supported = 0.0;
        self.air_pitch = 0.0;
        self.air_roll = 0.0;
        self.air_yaw = 0.0;
    }

    // ─── ground ───────────────────────────────────────────────────────────

    fn pose_of(c: i32) -> Pose {
        const FRONT: i32 = StuntFrame::FRONT_LEFT | StuntFrame::FRONT_RIGHT;
        const REAR: i32 = StuntFrame::REAR_LEFT | StuntFrame::REAR_RIGHT;
        const LEFT: i32 = StuntFrame::FRONT_LEFT | StuntFrame::REAR_LEFT;
        const RIGHT: i32 = StuntFrame::FRONT_RIGHT | StuntFrame::REAR_RIGHT;
        if (c & FRONT) == 0 && (c & REAR) == REAR {
            return Pose::Wheelie;
        }
        if (c & REAR) == 0 && (c & FRONT) == FRONT {
            return Pose::NoseWheelie;
        }
        if ((c & LEFT) == 0 && (c & RIGHT) == RIGHT) || ((c & RIGHT) == 0 && (c & LEFT) == LEFT) {
            return Pose::TwoWheels;
        }
        Pose::None
    }

    fn track_pose(&mut self, dt: f32, contact: i32, speed_kmh: f32) {
        let pose = if speed_kmh >= Self::POSE_MIN_SPEED_KMH { Self::pose_of(contact) } else { Pose::None };
        if pose != Pose::None {
            if pose != self.pose {
                self.end_pose();
                self.pose = pose;
            }
            self.pose_time += dt;
            self.pose_gap = 0.0;
            self.combo_gap = 0.0; // a running stunt keeps the combo open
        } else if self.pose != Pose::None {
            self.pose_gap += dt;
            if self.pose_gap >= Self::POSE_GRACE_SECONDS {
                self.end_pose();
            }
        }
    }

    fn end_pose(&mut self) {
        let pose = self.pose;
        let time = self.pose_time;
        self.pose = Pose::None;
        self.pose_time = 0.0;
        self.pose_gap = 0.0;
        if pose == Pose::None || time < Self::POSE_MIN_SECONDS {
            return;
        }
        match pose {
            Pose::Wheelie => {
                self.stats.wheelies += 1;
                self.add_trick(StuntEventKind::Wheelie, Self::WHEELIE_POINTS_PER_SECOND * time, time);
            }
            Pose::NoseWheelie => {
                self.stats.nose_wheelies += 1;
                self.add_trick(StuntEventKind::NoseWheelie, Self::NOSE_WHEELIE_POINTS_PER_SECOND * time, time);
            }
            Pose::TwoWheels => {
                self.stats.two_wheels += 1;
                self.add_trick(StuntEventKind::TwoWheels, Self::TWO_WHEELS_POINTS_PER_SECOND * time, time);
            }
            Pose::None => {}
        }
        self.stats.longest_pose_seconds = max(self.stats.longest_pose_seconds, time);
    }

    fn track_donut(&mut self, dt: f32, contact: i32, speed_kmh: f32, yaw_deg: f32) {
        let rate = yaw_deg / dt;
        let grounded = bit_count(contact) >= 3;
        if grounded && speed_kmh >= Self::DONUT_MIN_SPEED_KMH && rate.abs() >= Self::DONUT_MIN_YAW_RATE_DEG {
            if self.donut_yaw != 0.0 && sign(yaw_deg) != sign(self.donut_yaw) {
                self.donut_yaw = 0.0;
            }
            self.donut_yaw += yaw_deg;
            self.donut_drop = 0.0;
            // Ends: a rotation per frame is at most 180 degrees, so the sum is finite and every turn takes 360 off.
            while self.donut_yaw.abs() >= 360.0 {
                self.donut_yaw -= 360.0 * sign(self.donut_yaw) as f32;
                self.stats.donuts += 1;
                self.add_trick(StuntEventKind::Donut, Self::DONUT_POINTS, self.stats.donuts as f32);
            }
        } else if rate.abs() < Self::DONUT_DROP_YAW_RATE_DEG || !grounded {
            self.donut_drop += dt;
            if self.donut_drop >= 0.5 {
                self.donut_yaw = 0.0;
            }
        }
    }

    fn track_save(&mut self, contact: i32, tilt_deg: f32) {
        if tilt_deg >= Self::SAVE_TILT_DEG && !self.rolled_over {
            self.near_roll = true;
            self.near_roll_time = 0.0;
            return;
        }
        if !self.near_roll {
            return;
        }
        if tilt_deg <= Self::SAVE_RECOVER_TILT_DEG && bit_count(contact) >= 3 {
            self.near_roll = false;
            if let Some(jump) = self.pending_jump.take() {
                self.award_jump(jump);
            }
            self.stats.saves += 1;
            self.add_trick(StuntEventKind::Save, Self::SAVE_POINTS, self.stats.saves as f32);
        }
    }

    fn track_tilt(&mut self, dt: f32, tilt_deg: f32) {
        if self.near_roll {
            self.near_roll_time += dt;
            if self.near_roll_time > Self::SAVE_WINDOW_SECONDS || self.rolled_over {
                self.near_roll = false;
                // Not upright in time after a crooked landing: a crash after all.
                if let Some(jump) = self.pending_jump {
                    self.crash_landing(jump.air);
                }
            }
        }
        if tilt_deg >= Self::ROLLOVER_TILT_DEG && !self.in_air {
            self.over_time += dt;
            self.upright_time = 0.0;
            if !self.rolled_over && self.over_time >= Self::ROLLOVER_HOLD_SECONDS {
                self.rolled_over = true;
                self.near_roll = false;
                if let Some(jump) = self.pending_jump {
                    self.crash_landing(jump.air);
                }
                self.stats.rollovers += 1;
                let points = self.add_destruction(Self::ROLLOVER_POINTS);
                self.raise(StuntEvent::new(
                    StuntEventKind::Rollover,
                    points,
                    self.combo_multiplier,
                    self.stats.rollovers as f32,
                ));
                self.end_pose();
                if self.combo_active {
                    self.lose_combo();
                }
            }
        } else {
            self.over_time = 0.0;
            if tilt_deg < 45.0 {
                self.upright_time += dt;
                if self.upright_time >= 1.0 {
                    self.rolled_over = false;
                }
            } else {
                self.upright_time = 0.0;
            }
        }
    }

    // ─── combo ────────────────────────────────────────────────────────────

    fn add_trick(&mut self, kind: StuntEventKind, points: f32, value: f32) {
        if !self.combo_active {
            self.combo_active = true;
            self.combo_points = 0.0;
            self.combo_tricks = 0;
            self.combo_multiplier = 1.0;
        }
        let multiplier = self.combo_multiplier;
        let scored = points * multiplier;
        self.combo_points += scored;
        self.combo_tricks += 1;
        self.combo_multiplier = min(Self::MAX_COMBO_MULTIPLIER, 1.0 + Self::COMBO_STEP * self.combo_tricks as f32);
        self.combo_gap = 0.0;
        self.stats.tricks += 1;
        self.raise(StuntEvent::new(kind, scored, multiplier, value));
    }

    fn bank_combo(&mut self) {
        let points = self.combo_points;
        let tricks = self.combo_tricks;
        self.stats.style_points += points;
        self.stats.combos_banked += 1;
        let best = points > self.stats.best_combo_points;
        if best {
            self.stats.best_combo_points = points;
        }
        self.raise(StuntEvent::new(StuntEventKind::ComboBanked, points, self.combo_multiplier, tricks as f32));
        if best && self.stats.combos_banked > 1 {
            self.raise(StuntEvent::new(StuntEventKind::NewBestCombo, points, self.combo_multiplier, tricks as f32));
        }
        self.clear_combo();
    }

    fn lose_combo(&mut self) {
        self.stats.combos_lost += 1;
        self.stats.style_points_lost += self.combo_points;
        self.raise(StuntEvent::new(
            StuntEventKind::ComboLost,
            self.combo_points,
            self.combo_multiplier,
            self.combo_tricks as f32,
        ));
        self.clear_combo();
    }

    fn clear_combo(&mut self) {
        self.combo_active = false;
        self.combo_gap = 0.0;
        self.combo_points = 0.0;
        self.combo_tricks = 0;
        self.combo_multiplier = 1.0;
    }

    // ─── helpers ──────────────────────────────────────────────────────────

    fn reset_motion(&mut self) {
        self.clear_air();
        self.pose = Pose::None;
        self.pose_time = 0.0;
        self.pose_gap = 0.0;
        self.donut_yaw = 0.0;
        self.donut_drop = 0.0;
        self.near_roll = false;
        self.near_roll_time = 0.0;
        self.over_time = 0.0;
        self.upright_time = 0.0;
        self.rolled_over = false;
        self.pending_jump = None;
        self.accel_z = 0.0;
    }

    fn remember(&mut self, f: &StuntFrame) {
        self.has_prev = true;
        self.prev_sim_time = f.sim_time;
        self.prev_pos = f.position;
        self.prev_vel = f.velocity;
        self.prev_fwd = normalize(f.forward, Vec3::UNIT_Y);
        self.prev_up = normalize(f.up, Vec3::UNIT_Z);
        self.prev_right = normalize(self.prev_fwd.cross(self.prev_up), Vec3::UNIT_X);
    }

    /// The rotation from one orientation to the next, as a vector in degrees (axis x angle). Exact, not only for
    /// small angles: sin(angle) x axis = half the sum of old x new, cos(angle) = (trace - 1) / 2.
    pub fn rotation_deg(r0: Vec3, f0: Vec3, u0: Vec3, r1: Vec3, f1: Vec3, u1: Vec3) -> Vec3 {
        let w = (r0.cross(r1) + f0.cross(f1) + u0.cross(u1)) * 0.5;
        let sin = w.length();
        let cos = (r0.dot(r1) + f0.dot(f1) + u0.dot(u1) - 1.0) * 0.5;
        if sin < 1e-6 {
            return Vec3::ZERO;
        }
        let angle = sin.atan2(cos.clamp(-1.0, 1.0)) * 180.0 / std::f32::consts::PI;
        w / sin * angle
    }

    fn raise(&mut self, e: StuntEvent) {
        if let Some(mut handler) = self.handler.take() {
            handler(self, &e);
            self.handler = Some(handler);
        }
    }
}

#[cfg(test)]
mod tests {
    //! The destruction cases of `tools/modes-sim`: a monster truck at 60 Hz, as the BeamNG bridge sends. Angles in
    //! degrees: yaw around the vertical axis, pitch around the lateral axis (+ = nose up), roll around the length
    //! axis.

    use super::super::VehicleDamage;
    use super::*;
    use std::cell::RefCell;
    use std::rc::Rc;

    const DT: f32 = 1.0 / 60.0;
    const G: f32 = 9.81;
    const ALL: i32 = 15;
    const REAR: i32 = StuntFrame::REAR_LEFT | StuntFrame::REAR_RIGHT;
    const FRONT: i32 = StuntFrame::FRONT_LEFT | StuntFrame::FRONT_RIGHT;
    const LEFT: i32 = StuntFrame::FRONT_LEFT | StuntFrame::REAR_LEFT;

    /// `Vector3.Transform` with yaw (Z) * pitch (X) * roll (Y): the roll is applied first, the yaw last.
    fn rotate(v: Vec3, yaw_deg: f32, pitch_deg: f32, roll_deg: f32) -> Vec3 {
        let r = |d: f32| d * std::f32::consts::PI / 180.0;
        let (s, c) = r(roll_deg).sin_cos();
        let v = Vec3::new(v.x * c + v.z * s, v.y, -v.x * s + v.z * c);
        let (s, c) = r(pitch_deg).sin_cos();
        let v = Vec3::new(v.x, v.y * c - v.z * s, v.y * s + v.z * c);
        let (s, c) = r(yaw_deg).sin_cos();
        Vec3::new(v.x * c - v.y * s, v.x * s + v.y * c, v.z)
    }

    struct Truck {
        scorer: DestructionScorer,
        events: Rc<RefCell<Vec<StuntEvent>>>,
        time: f32,
        pos: Vec3,
        pitch: f32,
        roll: f32,
        yaw: f32,
        damage: VehicleDamage,
        other_gap: f32,
        collision: f32,
        dealt: f32,
        wrecked: i32,
    }

    #[derive(Default)]
    struct Jump {
        pitch_deg: f32,
        roll_deg: f32,
        land_on_roof: bool,
        land_crooked: bool,
    }

    impl Truck {
        fn new() -> Self {
            let events = Rc::new(RefCell::new(Vec::new()));
            let sink = events.clone();
            let mut scorer = DestructionScorer::new();
            scorer.set_event_handler(Some(Box::new(move |_, e| sink.borrow_mut().push(e.clone()))));
            Self {
                scorer,
                events,
                time: 0.0,
                pos: Vec3::ZERO,
                pitch: 0.0,
                roll: 0.0,
                yaw: 0.0,
                damage: VehicleDamage::none(),
                other_gap: f32::NAN,
                collision: 0.0,
                dealt: f32::NAN,
                wrecked: 0,
            }
        }

        fn events(&self) -> Vec<StuntEvent> {
            self.events.borrow().clone()
        }

        fn count(&self, kind: StuntEventKind) -> usize {
            self.events.borrow().iter().filter(|e| e.kind == kind).count()
        }

        fn first(&self, kind: StuntEventKind) -> StuntEvent {
            self.events.borrow().iter().find(|e| e.kind == kind).cloned().unwrap_or_else(|| panic!("no {kind:?}"))
        }

        fn stats(&self) -> &DestructionRunStats {
            self.scorer.stats()
        }

        fn send(&mut self, velocity: Vec3, contact: i32) {
            let frame = StuntFrame {
                sim_time: self.time,
                position: self.pos,
                velocity,
                forward: rotate(Vec3::UNIT_Y, self.yaw, self.pitch, self.roll),
                up: rotate(Vec3::UNIT_Z, self.yaw, self.pitch, self.roll),
                wheel_contact: contact,
                wheel_contact_known: true,
                damage: self.damage.clone(),
                other_gap: self.other_gap,
                collision_magnitude: self.collision,
                damage_dealt: self.dealt,
                cars_wrecked: self.wrecked,
            };
            self.scorer.update(&frame);
        }

        fn heading(&self, speed: f32) -> Vec3 {
            rotate(Vec3::UNIT_Y, self.yaw, 0.0, 0.0) * speed
        }

        fn drive(&mut self, seconds: f32, speed: f32) {
            self.drive_as(seconds, speed, ALL, 0.0, 0.0, false);
        }

        fn drive_on(&mut self, seconds: f32, speed: f32, contact: i32) {
            self.drive_as(seconds, speed, contact, 0.0, 0.0, false);
        }

        fn drive_as(&mut self, seconds: f32, speed: f32, contact: i32, yaw_rate_deg: f32, roll_deg: f32, duplicate: bool) {
            self.roll = if roll_deg != 0.0 {
                roll_deg
            } else if contact == 0 {
                self.roll
            } else {
                0.0
            };
            if contact != 0 && roll_deg == 0.0 && (self.pitch % 360.0).abs() < 1.0 {
                self.pitch = 0.0;
            }
            let steps = (seconds / DT).round() as i32;
            for _ in 0..steps {
                self.time += DT;
                self.yaw += yaw_rate_deg * DT;
                let v = self.heading(speed);
                self.pos = self.pos + v * DT;
                self.send(v, contact);
                if duplicate {
                    self.send(v, contact);
                }
            }
        }

        /// A jump with this vertical speed; the rotation goes evenly over the flight. Gives air time, height and
        /// distance.
        fn jump(&mut self, vz: f32, how: Jump) -> (f32, f32, f32) {
            let speed = 15.0;
            let start = self.pos;
            let air = 2.0 * vz / G;
            let steps = (air / DT).round() as i32;
            let (mut z, mut v, mut max_z) = (0.0f32, vz, 0.0f32);
            for _ in 0..steps {
                self.time += DT;
                v -= G * DT;
                z = (z + v * DT).max(0.0);
                max_z = max_z.max(z);
                self.pitch += how.pitch_deg / steps as f32;
                self.roll += how.roll_deg / steps as f32;
                let h = self.heading(speed);
                self.pos = Vec3::new(self.pos.x + h.x * DT, self.pos.y + h.y * DT, z);
                self.send(Vec3::new(h.x, h.y, v), 0);
            }
            self.pos.z = 0.0;
            let mut contact = if how.land_on_roof { 0 } else { ALL };
            if how.land_crooked {
                contact = LEFT;
            }
            // Came down: stay in this attitude for a moment (carried, so no free fall any more).
            for _ in 0..12 {
                self.time += DT;
                let h = self.heading(if how.land_on_roof { 2.0 } else { speed });
                self.pos = self.pos + h * DT;
                self.send(h, contact);
            }
            if how.land_crooked {
                self.roll = 0.0;
            }
            let (dx, dy) = (self.pos.x - start.x, self.pos.y - start.y);
            (air, max_z, (dx * dx + dy * dy).sqrt())
        }

        /// Resetting the vehicle in the game: the game time starts again.
        fn reset_vehicle(&mut self) {
            self.time = 0.0;
            self.pitch = 0.0;
            self.roll = 0.0;
        }
    }

    #[test]
    fn driving_straight_gives_nothing() {
        let mut t = Truck::new();
        t.drive(5.0, 15.0);
        t.scorer.finish();
        assert!(t.events().is_empty());
        assert_eq!(t.stats().total_points(), 0.0);
        assert!((t.stats().seconds - 5.0).abs() < 0.02);
        assert!((t.stats().max_speed_kmh - 54.0).abs() < 0.01);
    }

    #[test]
    fn a_long_jump_landed_straight_is_big_air_and_banks_after_three_seconds() {
        let mut t = Truck::new();
        t.drive(1.0, 15.0);
        let (air, height, distance) = t.jump(8.0, Jump::default());
        t.drive(4.0, 15.0);
        let expected = DestructionScorer::AIR_POINTS_PER_SECOND * air
            + DestructionScorer::HEIGHT_POINTS_PER_METER * height
            + DestructionScorer::DISTANCE_POINTS_PER_METER * distance;
        let jump = t.first(StuntEventKind::BigAir);
        assert_eq!((t.stats().jumps, t.stats().big_airs, t.count(StuntEventKind::BigAir)), (1, 1, 1));
        assert!((jump.points - expected).abs() < expected * 0.08, "{} against {expected}", jump.points);
        assert_eq!(jump.multiplier, 1.0);
        assert!((jump.value - air).abs() < 0.05, "the value is the air time: {}", jump.value);
        assert_eq!(t.count(StuntEventKind::ComboBanked), 1);
        assert_eq!(t.count(StuntEventKind::NewBestCombo), 0, "the first combo is not announced as a record");
        assert!((t.stats().style_points - jump.points).abs() < 1.0);
        assert_eq!(t.stats().best_combo_points, t.stats().style_points);
        assert!(!t.scorer.combo_active());
    }

    #[test]
    fn flips_and_rolls_in_the_air() {
        let mut t = Truck::new();
        t.drive(1.0, 15.0);
        t.jump(9.0, Jump { pitch_deg: 360.0, ..Default::default() });
        t.drive(4.0, 15.0);
        assert_eq!((t.count(StuntEventKind::Backflip), t.stats().backflips), (1, 1));
        assert_eq!(t.first(StuntEventKind::Backflip).value, 1.0);
        assert!(t.stats().style_points > DestructionScorer::BACKFLIP_POINTS);

        // A flip of 320 degrees counts too (nobody lands on exactly 360).
        let mut t = Truck::new();
        t.drive(1.0, 15.0);
        t.jump(9.0, Jump { pitch_deg: -320.0, ..Default::default() });
        t.drive(4.0, 15.0);
        assert_eq!((t.count(StuntEventKind::Frontflip), t.stats().frontflips, t.stats().backflips), (1, 1, 0));

        let mut t = Truck::new();
        t.drive(1.0, 15.0);
        t.jump(9.0, Jump { roll_deg: 360.0, ..Default::default() });
        t.drive(4.0, 15.0);
        assert_eq!((t.count(StuntEventKind::BarrelRoll), t.stats().barrel_rolls), (1, 1));
    }

    #[test]
    fn half_a_flip_onto_the_roof_is_a_crash_landing_and_then_a_rollover() {
        let mut t = Truck::new();
        t.drive(1.0, 15.0);
        t.jump(8.0, Jump { pitch_deg: 180.0, land_on_roof: true, ..Default::default() });
        t.drive_on(3.0, 0.0, 0);
        assert_eq!((t.count(StuntEventKind::CrashLanding), t.stats().jumps), (1, 0));
        assert_eq!(t.stats().rollovers, 1);
        assert!(t.stats().destruction_points >= DestructionScorer::ROLLOVER_POINTS);
        assert_eq!(t.stats().style_points, 0.0);
    }

    #[test]
    fn a_truck_lying_on_its_roof_does_not_jump() {
        let mut t = Truck::new();
        t.pitch = 180.0;
        t.drive_on(4.0, 0.0, 0);
        assert_eq!((t.stats().jumps, t.count(StuntEventKind::CrashLanding)), (0, 0));
        assert!(!t.scorer.in_air());
        assert_eq!(t.scorer.air_time(), 0.0);
    }

    #[test]
    fn a_wheelie_of_two_seconds_counts_and_one_of_four_tenths_does_not() {
        let mut t = Truck::new();
        t.drive(1.0, 6.0);
        t.drive_on(2.0, 6.0, REAR);
        t.drive(1.0, 6.0);
        t.drive_on(0.4, 6.0, REAR);
        t.drive(4.0, 6.0);
        assert_eq!(t.count(StuntEventKind::Wheelie), 1);
        let w = t.first(StuntEventKind::Wheelie);
        assert!((w.value - 2.0).abs() < 0.1, "{}", w.value);
        assert!((w.points - 2.0 * DestructionScorer::WHEELIE_POINTS_PER_SECOND).abs() < 40.0);
        assert_eq!(t.stats().wheelies, 1);
        assert_eq!(t.stats().longest_pose_seconds, w.value);
    }

    #[test]
    fn nose_wheelie_and_two_wheels_on_one_side() {
        let mut t = Truck::new();
        t.drive(1.0, 6.0);
        t.drive_on(1.5, 6.0, FRONT);
        t.drive(4.0, 6.0);
        t.drive_as(1.5, 8.0, LEFT, 0.0, 40.0, false);
        t.drive(4.0, 8.0);
        assert_eq!((t.count(StuntEventKind::NoseWheelie), t.count(StuntEventKind::TwoWheels)), (1, 1));
        assert_eq!((t.stats().nose_wheelies, t.stats().two_wheels, t.stats().saves), (1, 1, 0));
    }

    #[test]
    fn eight_hundred_degrees_of_yaw_are_two_donuts() {
        let mut t = Truck::new();
        t.drive(1.0, 3.0);
        t.drive_as(4.0, 3.0, ALL, 200.0, 0.0, false);
        t.drive(4.0, 3.0);
        assert_eq!((t.stats().donuts, t.count(StuntEventKind::Donut)), (2, 2));
        let donuts: Vec<_> = t.events().into_iter().filter(|e| e.kind == StuntEventKind::Donut).collect();
        assert_eq!((donuts[0].points, donuts[0].multiplier, donuts[0].value), (300.0, 1.0, 1.0));
        assert_eq!((donuts[1].points, donuts[1].multiplier, donuts[1].value), (450.0, 1.5, 2.0));
    }

    #[test]
    fn a_jump_within_three_seconds_of_a_wheelie_counts_one_and_a_half_times() {
        let mut t = Truck::new();
        t.drive(1.0, 8.0);
        t.drive_on(1.5, 8.0, REAR);
        t.drive(1.0, 12.0);
        t.jump(7.0, Jump::default());
        t.drive(4.0, 12.0);
        let jump = t
            .events()
            .into_iter()
            .find(|e| matches!(e.kind, StuntEventKind::Jump | StuntEventKind::BigAir))
            .expect("a jump");
        assert_eq!(jump.multiplier, 1.5);
        assert_eq!(t.count(StuntEventKind::ComboBanked), 1);
        let banked = t.first(StuntEventKind::ComboBanked);
        assert_eq!(banked.value, 2.0);
        assert_eq!(banked.multiplier, 2.0, "the multiplier the next stunt would have had");
    }

    #[test]
    fn almost_over_and_upright_again_is_a_save() {
        let mut t = Truck::new();
        t.drive(1.0, 8.0);
        t.drive_as(0.8, 8.0, LEFT, 0.0, 70.0, false);
        t.drive(4.0, 8.0);
        assert_eq!((t.stats().saves, t.count(StuntEventKind::Save)), (1, 1));
    }

    #[test]
    fn a_crooked_landing_that_is_saved_counts_the_jump_and_a_save() {
        let mut t = Truck::new();
        t.drive(1.0, 15.0);
        t.jump(8.0, Jump { roll_deg: 65.0, land_crooked: true, ..Default::default() });
        t.drive(1.0, 15.0);
        t.drive(4.0, 15.0);
        assert_eq!((t.stats().jumps, t.stats().saves, t.count(StuntEventKind::CrashLanding)), (1, 1, 0));
    }

    #[test]
    fn rolling_over_during_a_combo_loses_it() {
        let mut t = Truck::new();
        t.drive(1.0, 8.0);
        t.drive_on(1.5, 8.0, REAR);
        t.drive(0.5, 8.0);
        t.roll = 120.0;
        t.drive_on(2.0, 0.0, 0);
        assert_eq!(t.count(StuntEventKind::ComboLost), 1);
        assert_eq!(t.stats().style_points, 0.0);
        assert!(t.stats().style_points_lost > 0.0);
        assert_eq!((t.stats().combos_lost, t.stats().rollovers), (1, 1));
    }

    #[test]
    fn wrecking_the_own_truck_gives_points_and_a_repair_takes_none_away() {
        let mut t = Truck::new();
        t.drive(1.0, 10.0);
        t.damage = VehicleDamage {
            destruction: 0.2,
            parts_damaged: 5,
            parts_lost: 2,
            last_lost_part: "Hood Panel".into(),
            alignment_damage: 0.1,
            alignment_axle: 1,
            ..Default::default()
        };
        t.drive(0.5, 10.0);
        // 20% broken = 2000, two panels off = 800.
        assert!((t.stats().destruction_points - 2800.0).abs() < 1.0);
        let part = t.first(StuntEventKind::PartLost);
        assert_eq!((part.value, part.points, part.text.as_deref()), (2.0, 800.0, Some("Hood Panel")));
        assert_eq!(t.stats().parts_lost, 2);
        t.damage = VehicleDamage::none();
        t.reset_vehicle();
        t.drive(1.0, 10.0);
        assert!((t.stats().destruction_points - 2800.0).abs() < 1.0);
        assert!(t.scorer.destruction_meter().abs() < 0.001);
        assert_eq!(t.stats().max_destruction, 0.2);
    }

    #[test]
    fn a_blow_with_a_car_next_to_the_truck_is_one_crush_a_second() {
        let mut t = Truck::new();
        t.drive(1.0, 8.0);
        t.other_gap = 0.8;
        t.collision = 800.0;
        t.drive(0.1, 8.0);
        t.drive(0.3, 8.0);
        t.collision = 0.0;
        t.other_gap = f32::NAN;
        t.drive(1.0, 8.0);
        assert_eq!((t.stats().crushes, t.count(StuntEventKind::Crush)), (1, 1));
        let crush = t.first(StuntEventKind::Crush);
        assert_eq!((crush.points, crush.value), (300.0, 800.0));
        assert!(!t.scorer.damage_dealt_known());
    }

    /// With PCB6 what you do to others counts: points by their damage, one event per collision, extra for a write-off.
    /// Driving flat at a distance is then off: the real damage to the other is known.
    #[test]
    fn damage_dealt_to_others() {
        let near = |a: f32, b: f32| (a - b).abs() < 1.0;
        let mut t = Truck::new();
        t.dealt = 0.0;
        t.drive(1.0, 8.0);
        // A collision: 4000 damage to the other in 0.3 s, with a car right next to us and a blow in our truck.
        t.other_gap = 0.8;
        t.collision = 800.0;
        for i in 1..=6 {
            t.dealt = i as f32 * 4000.0 / 6.0;
            t.drive(0.05, 8.0);
        }
        t.collision = 0.0;
        t.other_gap = f32::NAN;
        t.drive(0.3, 8.0);
        assert_eq!(t.count(StuntEventKind::Crush), 0, "the collision is still running");
        t.drive(0.5, 8.0);
        let hit = t.first(StuntEventKind::Crush);
        assert_eq!(t.count(StuntEventKind::Crush), 1);
        assert!(near(hit.value, 4000.0) && near(hit.points, 800.0), "{hit:?}");
        assert!(near(t.stats().destruction_points, 800.0) && near(t.stats().damage_dealt, 4000.0));

        // A small touch (500): points, no event.
        t.dealt += 500.0;
        t.drive(1.0, 8.0);
        assert_eq!(t.count(StuntEventKind::Crush), 1);
        assert!(near(t.stats().destruction_points, 900.0));

        // Write-off: 12,000 more and the counter at 1. One event (Wreck), no Crush next to it.
        t.dealt += 6000.0;
        t.drive(0.05, 8.0);
        t.dealt += 6000.0;
        t.wrecked = 1;
        t.drive(0.05, 8.0);
        t.drive(1.0, 8.0);
        let wreck = t.first(StuntEventKind::Wreck);
        assert_eq!((t.count(StuntEventKind::Wreck), t.count(StuntEventKind::Crush)), (1, 1));
        assert!(near(wreck.points, 12000.0 * 0.2 + 1500.0), "{wreck:?}");
        assert_eq!(t.stats().cars_wrecked, 1);

        // The mod reloaded (counter back to 0): no minus points, after that it just counts on.
        let before = t.stats().destruction_points;
        t.dealt = 0.0;
        t.wrecked = 0;
        t.drive(0.5, 8.0);
        assert!(near(t.stats().destruction_points, before));
        t.dealt = 2000.0;
        t.drive(0.05, 8.0);
        t.scorer.finish();
        assert_eq!(t.count(StuntEventKind::Crush), 2, "a collision still running is reported at the end");
        assert!(near(t.stats().destruction_points, before + 400.0));
        assert_eq!(t.stats().crushes, 3);
        assert!(t.scorer.damage_dealt_known());
    }

    #[test]
    fn the_same_packet_twice_does_not_count_double() {
        let mut t = Truck::new();
        t.drive(1.0, 6.0);
        t.drive_as(2.0, 6.0, REAR, 0.0, 0.0, true);
        t.drive(4.0, 6.0);
        let w = t.first(StuntEventKind::Wheelie);
        assert!((w.value - 2.0).abs() < 0.1, "{}", w.value);
    }

    #[test]
    fn the_rotation_from_the_orientation_is_right_for_big_steps_too() {
        let rot = DestructionScorer::rotation_deg(
            Vec3::UNIT_X,
            Vec3::UNIT_Y,
            Vec3::UNIT_Z,
            rotate(Vec3::UNIT_X, 0.0, 90.0, 0.0),
            rotate(Vec3::UNIT_Y, 0.0, 90.0, 0.0),
            rotate(Vec3::UNIT_Z, 0.0, 90.0, 0.0),
        );
        assert!((rot.x - 90.0).abs() < 0.01 && rot.y.abs() < 0.01 && rot.z.abs() < 0.01, "{rot:?}");
        let none = DestructionScorer::rotation_deg(
            Vec3::UNIT_X,
            Vec3::UNIT_Y,
            Vec3::UNIT_Z,
            Vec3::UNIT_X,
            Vec3::UNIT_Y,
            Vec3::UNIT_Z,
        );
        assert_eq!(none, Vec3::ZERO);
    }

    #[test]
    fn without_wheel_contact_data_only_the_wrecking_counts() {
        let mut scorer = DestructionScorer::new();
        let mut frame = StuntFrame::default();
        for i in 0..120 {
            frame.sim_time = i as f32 * DT;
            frame.velocity = Vec3::new(0.0, 10.0, -9.81 * frame.sim_time);
            frame.damage.destruction = if i >= 60 { 0.1 } else { 0.0 };
            scorer.update(&frame);
        }
        assert!(!scorer.in_air());
        assert_eq!(scorer.stats().jumps, 0);
        assert!((scorer.stats().destruction_points - 1000.0).abs() < 0.01);
    }

    #[test]
    fn reset_clears_the_run_and_keeps_the_threshold() {
        let mut t = Truck::new();
        t.scorer.collision_threshold = 123.0;
        t.drive(1.0, 6.0);
        t.drive_on(2.0, 6.0, REAR);
        t.drive(0.5, 6.0);
        assert!(t.scorer.combo_active());
        assert_eq!(t.scorer.combo_multiplier(), 1.5);
        assert_eq!(t.scorer.combo_tricks(), 1);
        assert!(t.scorer.combo_time_left() > 0.8 && t.scorer.combo_time_left() < 1.0);
        t.scorer.reset();
        assert!(!t.scorer.combo_active());
        assert_eq!((t.scorer.combo_points(), t.scorer.combo_multiplier(), t.scorer.combo_time_left()), (0.0, 1.0, 0.0));
        assert_eq!(*t.scorer.stats(), DestructionRunStats::default());
        assert_eq!(t.scorer.collision_threshold, 123.0);
    }

    #[test]
    fn kinds_print_their_csharp_names() {
        assert_eq!(format!("{:?}", StuntEventKind::NoseWheelie), "NoseWheelie");
        assert_eq!(format!("{:?}", Pose::TwoWheels), "TwoWheels");
    }
}
