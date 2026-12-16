//! Port of `Destruction/StuntFrame.cs`.

use super::{Vec3, VehicleDamage};

/// The state of the car as the destruction scoring wants it, from one packet of the game. World axes with Z up
/// (BeamNG). Only games that know which wheels touch the ground can recognise jumps and wheelies; without that
/// (`wheel_contact_known` false) only the wrecking counts.
#[derive(Debug, Clone, PartialEq)]
pub struct StuntFrame {
    /// Game time of this packet (s). Runs back after a reset of the vehicle.
    pub sim_time: f32,
    /// World position (m).
    pub position: Vec3,
    /// World velocity (m/s).
    pub velocity: Vec3,
    /// Driving direction (unit vector).
    pub forward: Vec3,
    /// "Up" of the car (unit vector).
    pub up: Vec3,
    /// Bits FL FR RL RR: this wheel touches the ground.
    pub wheel_contact: i32,
    /// Do we know the ground contact of all four wheels?
    pub wheel_contact_known: bool,
    /// Damage per part.
    pub damage: VehicleDamage,
    /// Room to the nearest other vehicle (m), NaN when unknown.
    pub other_gap: f32,
    /// Damage that was added since the previous packet (energy, J).
    pub collision_magnitude: f32,
    /// Damage other cars took from us, added up (BeamNG bridge from PCB6); NaN when the game does not report it.
    /// When it falls back, the count started again (another car, the mod reloaded).
    pub damage_dealt: f32,
    /// Cars we wrote off, added up like `damage_dealt`.
    pub cars_wrecked: i32,
}

impl StuntFrame {
    pub const FRONT_LEFT: i32 = 1;
    pub const FRONT_RIGHT: i32 = 2;
    pub const REAR_LEFT: i32 = 4;
    pub const REAR_RIGHT: i32 = 8;
}

impl Default for StuntFrame {
    /// A car standing still and upright, facing +Y, with nothing measured around it (the optional values of the C#
    /// record at their defaults: `damage_dealt` NaN, `cars_wrecked` 0).
    fn default() -> Self {
        Self {
            sim_time: 0.0,
            position: Vec3::ZERO,
            velocity: Vec3::ZERO,
            forward: Vec3::UNIT_Y,
            up: Vec3::UNIT_Z,
            wheel_contact: 0,
            wheel_contact_known: false,
            damage: VehicleDamage::none(),
            other_gap: f32::NAN,
            collision_magnitude: 0.0,
            damage_dealt: f32::NAN,
            cars_wrecked: 0,
        }
    }
}
