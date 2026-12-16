//! Port of `Models/VehicleDamage.cs`.

/// Damage as a game knows it per part (BeamNG through the bridge, PCB3). The drift scoring uses it to reward a lost
/// bumper and to see a wheel out of line as a crash; the destruction mode counts the wrecking with it.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct VehicleDamage {
    /// 0..1: how much of the car is broken, weighted by the value of the parts.
    pub destruction: f32,
    /// Parts with visible damage.
    pub parts_damaged: i32,
    /// Body panels broken or off, added up since the vehicle was loaded or reset.
    pub parts_lost: i32,
    /// Name (from the game) of the body panel lost last.
    pub last_lost_part: String,
    /// 0..1: the worst damage to suspension or steering.
    pub alignment_damage: f32,
    /// Which axle has that damage: 1 front, 2 rear, 3 both, 0 unknown.
    pub alignment_axle: i32,
    /// Bits FL FR RL RR: wheel off.
    pub wheels_broken: i32,
    /// Bits FL FR RL RR: tyre flat.
    pub tyres_deflated: i32,
}

impl VehicleDamage {
    /// The C# `VehicleDamage.None`: nothing broken.
    pub fn none() -> Self {
        Self::default()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn none_is_an_undamaged_car() {
        let d = VehicleDamage::none();
        assert_eq!((d.destruction, d.parts_damaged, d.parts_lost, d.alignment_damage), (0.0, 0, 0, 0.0));
        assert_eq!((d.alignment_axle, d.wheels_broken, d.tyres_deflated), (0, 0, 0));
        assert_eq!(d.last_lost_part, "");
    }
}
