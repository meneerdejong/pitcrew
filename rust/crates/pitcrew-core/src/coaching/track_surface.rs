//! Port of `Coaching/TrackSurface.cs`.

/// What the wheels are on, from the surface the game reports per wheel. Only Automobilista 2 gives it (the terrain
/// enum of its shared memory, Docs/SharedMemory/.../SharedMemory.h); every other game reports 0 (road), so nothing
/// here ever fires for them.
///
/// Two things matter to the coach:
///  - Off: the car on grass, gravel, sand or dirt (three wheels, or all four off the track with two there). The car
///    lost grip, the run says nothing about the corner.
///  - Wide: all four wheels beyond the edge of the track (tarmac run-off, the painted area outside the lines). The car
///    kept its grip, but it is outside the track limits: AMS2 did not invalidate the lap (Les Combes at Spa, 1
///    October, four wheels on the run-off in the middle of the chicane most laps), so without this the coach took that
///    cut as the best way through and coached the driver towards it.
pub struct TrackSurface;

// The track itself: road, kerbs (rumble strips), drains at the edge, the legal painted concrete.
const TRACK: [u32; 21] = [
    0, 1, 2, 3, 4, 5, // road, low grip road, bumpy road 1-3, marbles
    10, 11, // rumble strips, drains
    21, 25, 29, 35, 37, // pavement, exit rumble strips, cobbles, damaged road, bumpy cobbles
    40, 41, 48, 50, // B1/B2 rumbles, paint concrete, rally tarmac
    19, 20, 30, 31, // dirt road, bumpy dirt road, sand road, baked clay: the track on a rallycross/dirt layout
];

// Surfaces that take the grip away.
const NO_GRIP: [u32; 14] = [
    6, 7, 8, 9, // grassy berms, grass, gravel, bumpy gravel
    15, 16, 17, 18, // sand, bumpy sand, dirt, bumpy dirt
    22, 24, 27, 28, // dirt bank, dry verge, long grass, slope grass
    42, 43, // rough sand medium/heavy
];

impl TrackSurface {
    /// Off: three wheels on grass or gravel, or the whole car off the track with two of them there. Two wheels
    /// dropping onto the grass on an exit, with the other two on the kerb, is running wide, not an off: with "two
    /// wheels" Jack said "you went off" a dozen times in a Formula V10 race at Cascais.
    pub fn is_off(terrain: &[u32]) -> bool {
        if terrain.len() < 4 {
            return false;
        }
        let (mut no_grip, mut track) = (0, 0);
        for t in &terrain[..4] {
            if NO_GRIP.contains(t) {
                no_grip += 1;
            } else if TRACK.contains(t) {
                track += 1;
            }
        }
        no_grip >= 3 || (no_grip >= 2 && track == 0)
    }

    /// Wheels on grass, gravel, sand or dirt; -1 when the game does not report the surface.
    pub fn no_grip_wheels(terrain: &[u32]) -> i32 {
        if terrain.len() < 4 {
            return -1;
        }
        terrain[..4].iter().filter(|t| NO_GRIP.contains(t)).count() as i32
    }

    /// The surfaces that are the track, for a query over stored telemetry (PostSessionAnalyzer).
    pub fn track_codes() -> &'static [u32] {
        &TRACK
    }

    /// The surfaces that take the grip away, for a query over stored telemetry.
    pub fn no_grip_codes() -> &'static [u32] {
        &NO_GRIP
    }

    pub fn is_wide(terrain: &[u32]) -> bool {
        if terrain.len() < 4 {
            return false;
        }
        !terrain[..4].iter().any(|t| TRACK.contains(t))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ROAD: u32 = 0;
    const KERB: u32 = 10;
    const GRASS: u32 = 7;
    const GRAVEL: u32 = 8;
    const RUN_OFF: u32 = 12; // neither the track nor a surface that takes the grip away

    #[test]
    fn off_is_three_wheels_on_no_grip_or_the_whole_car_off_with_two_there() {
        assert!(!TrackSurface::is_off(&[ROAD; 4]));
        assert!(!TrackSurface::is_off(&[GRASS, GRASS, KERB, KERB]), "two on the grass, two on the kerb: wide, not off");
        assert!(TrackSurface::is_off(&[GRASS, GRASS, GRAVEL, ROAD]));
        assert!(TrackSurface::is_off(&[GRASS, GRASS, RUN_OFF, RUN_OFF]));
        assert!(!TrackSurface::is_off(&[GRASS, RUN_OFF, RUN_OFF, RUN_OFF]));
        assert!(!TrackSurface::is_off(&[]), "a game that does not report the surface");
        assert_eq!(TrackSurface::no_grip_wheels(&[GRASS, GRASS, GRAVEL, ROAD]), 3);
        assert_eq!(TrackSurface::no_grip_wheels(&[ROAD; 4]), 0);
        assert_eq!(TrackSurface::no_grip_wheels(&[ROAD; 3]), -1);
    }

    #[test]
    fn wide_is_all_four_wheels_beyond_the_edge() {
        assert!(TrackSurface::is_wide(&[RUN_OFF; 4]));
        assert!(TrackSurface::is_wide(&[GRASS; 4]), "on the grass is also beyond the edge");
        assert!(!TrackSurface::is_wide(&[RUN_OFF, RUN_OFF, RUN_OFF, KERB]));
        assert!(!TrackSurface::is_wide(&[ROAD; 4]));
        assert!(!TrackSurface::is_wide(&[RUN_OFF; 2]));
    }

    #[test]
    fn the_two_lists_are_the_csharp_ones_and_share_no_surface() {
        assert_eq!(TrackSurface::track_codes().len(), 21);
        assert_eq!(TrackSurface::no_grip_codes().len(), 14);
        assert!(TrackSurface::track_codes().iter().all(|c| !TrackSurface::no_grip_codes().contains(c)));
        // A dirt road is the track on a rallycross layout; dirt beside the track is not
        assert!(TrackSurface::track_codes().contains(&19) && TrackSurface::no_grip_codes().contains(&17));
    }
}
