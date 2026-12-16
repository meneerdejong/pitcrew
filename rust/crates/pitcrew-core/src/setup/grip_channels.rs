//! Port of `Setup/GripChannels.cs`.

use super::text::fixed;
use crate::models::{GameState, PitMode, TelemetryData};

const CORNER_ACCEL: f32 = 8.0;
const STRAIGHT_ACCEL: f32 = 1.0;
const MAX_VALUES: usize = 3000;
const WHEELS: [&str; 4] = ["FL", "FR", "RL", "RR"];

/// What a game gives per wheel for grip (slip angle, load, camber) and for the force feedback (aligning torque per
/// wheel, the torque on the steering shaft), written down once per car and track for sync.log (26 October 2026: the
/// owner wants Carlo to give camber advice where the tyre temperatures cannot, as in ACC with one temperature per
/// tyre). The documents of the games do not settle it: ACC's calls load and camber unused, and nobody says in what
/// unit AC and ACC give their slip angle. So after enough hard cornering the note says per channel whether the game
/// fills it, and its typical size: on the straight (static camber, the car's weight per wheel) and in the corners.
#[derive(Debug, Clone)]
pub struct GripChannels {
    key: String,
    cornering: usize,
    slip: Channel,
    load: Channel,
    camber: Channel,
    aligning: Channel,
    shaft: Channel,
    slip_speed: Channel,
    grip: Channel,
    stiffness: Channel,
    note: Option<String>,
}

impl Default for GripChannels {
    fn default() -> Self {
        Self {
            key: String::new(),
            cornering: 0,
            slip: Channel::new(&WHEELS),
            load: Channel::new(&WHEELS),
            camber: Channel::new(&WHEELS),
            aligning: Channel::new(&WHEELS),
            shaft: Channel::new(&[""]),
            slip_speed: Channel::new(&WHEELS),
            grip: Channel::new(&WHEELS),
            stiffness: Channel::new(&WHEELS),
            note: None,
        }
    }
}

impl GripChannels {
    /// Frames hard in a corner (over 0.8 g) before the note is written: a few laps of a track.
    pub const CORNERING_FRAMES: usize = 600;

    pub fn new() -> Self {
        Self::default()
    }

    /// The note, once there is one for this car and track; `None` before that.
    pub fn note(&self) -> Option<&str> {
        self.note.as_deref()
    }

    pub fn add(&mut self, game: &str, t: &TelemetryData) {
        let key = format!("{game}|{}|{}", t.car_name, t.track_name);
        if key != self.key {
            self.key = key;
            self.cornering = 0;
            self.note = None;
            for c in self.channels_mut() {
                c.clear();
            }
        }
        if self.note.is_some()
            || t.game_state != GameState::IngamePlaying
            || t.viewing_other_car
            || t.speed < 15.0
            || t.pit_mode != PitMode::None
        {
            return;
        }
        let accel = &t.local_acceleration;

        let lat = accel[0].abs();
        let corner = lat >= CORNER_ACCEL;
        let straight = lat < STRAIGHT_ACCEL && t.steering.abs() < 0.03 && t.brake < 0.05;
        let wheels = |values: &Option<[f32; 4]>| values.as_ref().map(|v| v.to_vec());
        self.slip.add(wheels(&t.tyre_slip_angle).as_deref(), corner, straight);
        self.load.add(wheels(&t.tyre_load).as_deref(), corner, straight);
        self.camber.add(wheels(&t.tyre_camber).as_deref(), corner, straight);
        self.aligning.add(wheels(&t.tyre_aligning_torque).as_deref(), corner, straight);
        let shaft = [t.steering_shaft_torque];
        self.shaft.add(if t.steering_shaft_torque.is_finite() { Some(&shaft[..]) } else { None }, corner, straight);
        self.slip_speed.add(wheels(&t.tyre_slip_speed).as_deref(), corner, straight);
        self.grip.add(wheels(&t.tyre_grip).as_deref(), corner, straight);
        self.stiffness.add(wheels(&t.tyre_lateral_stiffness).as_deref(), corner, straight);
        if corner {
            self.cornering += 1;
            if self.cornering >= Self::CORNERING_FRAMES {
                // What the game gives first; what this reader does not read for it at the end, in one go
                let channels = self.channels();
                let read: Vec<String> = channels
                    .iter()
                    .filter(|c| c.1.read)
                    .map(|(name, channel, unit, absolute, decimals)| {
                        format!("{name} {}", channel.describe(unit, *absolute, *decimals))
                    })
                    .collect();
                let not_read: Vec<&str> = channels.iter().filter(|c| !c.1.read).map(|c| c.0).collect();
                self.note = Some(format!(
                    "{game} / {}: {}{}",
                    t.car_name,
                    read.join("; "),
                    if not_read.is_empty() { String::new() } else { format!("; not read: {}", not_read.join(", ")) }
                ));
            }
        }
    }

    /// Name, channel, unit, whether its sign is only the corner's direction, and the decimals to print.
    fn channels(&self) -> [(&'static str, &Channel, &'static str, bool, usize); 8] {
        [
            ("slip angle", &self.slip, "", true, 1),
            ("load", &self.load, " N", false, 0),
            ("camber", &self.camber, " deg", false, 1),
            ("aligning torque", &self.aligning, " Nm", true, 1),
            ("steering torque", &self.shaft, " Nm", true, 1),
            // AMS2's three fields its header calls obsolete: does it still fill them?
            ("slip speed", &self.slip_speed, " m/s", true, 2),
            ("grip", &self.grip, "", false, 2),
            ("lateral stiffness", &self.stiffness, "", false, 0),
        ]
    }

    fn channels_mut(&mut self) -> [&mut Channel; 8] {
        [
            &mut self.slip,
            &mut self.load,
            &mut self.camber,
            &mut self.aligning,
            &mut self.shaft,
            &mut self.slip_speed,
            &mut self.grip,
            &mut self.stiffness,
        ]
    }
}

#[derive(Debug, Clone)]
struct Channel {
    read: bool,
    filled: bool,
    names: Vec<&'static str>,
    corner: Vec<Vec<f32>>,
    straight: Vec<Vec<f32>>,
}

impl Channel {
    fn new(names: &[&'static str]) -> Self {
        Self {
            read: false,
            filled: false,
            names: names.to_vec(),
            corner: vec![Vec::new(); names.len()],
            straight: vec![Vec::new(); names.len()],
        }
    }

    fn clear(&mut self) {
        self.read = false;
        self.filled = false;
        for l in self.corner.iter_mut().chain(self.straight.iter_mut()) {
            l.clear();
        }
    }

    fn add(&mut self, values: Option<&[f32]>, corner: bool, straight: bool) {
        let Some(values) = values.filter(|v| v.len() == self.names.len()) else { return };
        self.read = true;
        for (w, v) in values.iter().copied().enumerate() {
            if !v.is_finite() {
                continue;
            }
            if v != 0.0 {
                self.filled = true;
            }
            if corner && self.corner[w].len() < MAX_VALUES {
                self.corner[w].push(v);
            } else if straight && self.straight[w].len() < MAX_VALUES {
                self.straight[w].push(v);
            }
        }
    }

    /// "not read", "all zeros", or the medians per wheel on the straight and in the corners the 5-95% range (or, for
    /// a size whose sign is the corner's direction, the median and 95% of the size).
    fn describe(&self, unit: &str, absolute: bool, decimals: usize) -> String {
        if !self.read {
            return "not read for this game".to_owned();
        }
        if !self.filled {
            return "all zeros (not filled by the game)".to_owned();
        }
        let n = |v: f32| fixed(f64::from(v), decimals);
        let l = |name: &str, value: String| if name.is_empty() { value } else { format!("{name} {value}") };
        let straight: Vec<String> = self
            .names
            .iter()
            .enumerate()
            .map(|(w, name)| {
                l(name, if self.straight[w].is_empty() { "-".to_owned() } else { n(quantile(&self.straight[w], 0.5, false)) })
            })
            .collect();
        let corner: Vec<String> = self
            .names
            .iter()
            .enumerate()
            .map(|(w, name)| {
                let values = &self.corner[w];
                l(
                    name,
                    if values.is_empty() {
                        "-".to_owned()
                    } else if absolute {
                        format!("{}/{}", n(quantile(values, 0.5, true)), n(quantile(values, 0.95, true)))
                    } else {
                        format!("{}..{}", n(quantile(values, 0.05, false)), n(quantile(values, 0.95, false)))
                    },
                )
            })
            .collect();
        format!(
            "straight {}{unit}, corners {}{unit}{}",
            straight.join(" "),
            corner.join(" "),
            if absolute { " (size median/95%)" } else { " (5-95%)" }
        )
    }
}

fn quantile(values: &[f32], q: f32, absolute: bool) -> f32 {
    let mut v: Vec<f32> = values.iter().map(|x| if absolute { x.abs() } else { *x }).collect();
    v.sort_by(f32::total_cmp);
    let at = ((q * v.len() as f32) as usize).min(v.len() - 1);
    v[at]
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::setup::text::tests::assert_lines;

    fn frame(lat: f32, steer: f32, slip: Option<[f32; 4]>, load: Option<[f32; 4]>, camber: Option<[f32; 4]>) -> TelemetryData {
        TelemetryData {
            game_state: GameState::IngamePlaying,
            speed: 40.0,
            car_name: "GT3".into(),
            track_name: "Zandvoort".into(),
            steering: steer,
            local_acceleration: [lat, 0.0, 0.0],
            tyre_slip_angle: slip,
            tyre_load: load,
            tyre_camber: camber,
            ..Default::default()
        }
    }

    // tools/grip-test, "What a game gives per wheel: the GripChannels line in sync.log"
    #[test]
    fn the_note_says_what_the_game_gives() {
        let mut probe = GripChannels::new();
        for _ in 0..200 {
            probe.add("ACC", &frame(0.2, 0.0, Some([0.1; 4]), Some([0.0; 4]), None));
        }
        for i in 0..GripChannels::CORNERING_FRAMES - 1 {
            let lat = if i % 2 == 0 { 12.0 } else { -12.0 };
            probe.add("ACC", &frame(lat, 0.2, Some([4.0, -4.0, 3.0, -3.0]), Some([0.0; 4]), None));
        }
        assert!(probe.note().is_none(), "no note before enough hard cornering");
        probe.add("ACC", &frame(12.0, 0.2, Some([4.0, -4.0, 3.0, -3.0]), Some([0.0; 4]), None));
        let note = probe.note().unwrap_or("").to_owned();
        assert!(note.contains("slip angle straight") && note.contains("FL 4.0/4.0"), "{note}");
        assert!(note.contains("load all zeros"), "{note}");
        assert!(note.ends_with("not read: camber, aligning torque, steering torque, slip speed, grip, lateral stiffness"), "{note}");

        let mut ams2 = GripChannels::new();
        for i in 0..GripChannels::CORNERING_FRAMES {
            let mut f = frame(if i % 2 == 0 { 12.0 } else { -12.0 }, 0.2, None, None, None);
            f.tyre_slip_speed = Some([0.0; 4]);
            f.tyre_grip = Some([0.0; 4]);
            f.tyre_lateral_stiffness = Some([0.0; 4]);
            ams2.add("Automobilista 2", &f);
        }
        let ams2_note = ams2.note().unwrap_or("no note").to_owned();
        assert!(
            ams2_note.starts_with(
                "Automobilista 2 / GT3: slip speed all zeros (not filled by the game); grip all zeros (not filled by the game); lateral stiffness all zeros"
            ),
            "{ams2_note}"
        );

        let mut lmu = GripChannels::new();
        for i in 0..GripChannels::CORNERING_FRAMES {
            let mut f = frame(if i % 2 == 0 { 12.0 } else { -12.0 }, 0.2, None, None, None);
            f.steering_shaft_torque = if i % 2 == 0 { 9.0 } else { -9.0 };
            lmu.add("LMU", &f);
        }
        let lmu_note = lmu.note().unwrap_or("no note").to_owned();
        assert!(lmu_note.contains("steering torque straight - Nm, corners 9.0/9.0 Nm"), "{lmu_note}");

        // A car with everything, with numbers that differ per wheel and per frame.
        let mut full = GripChannels::new();
        for i in 0..1500 {
            let phase = i % 5;
            let lat = [0.3, 9.0, -11.0, 0.5, 13.0][phase];
            let steer = [0.0, 0.2, -0.25, 0.01, 0.3][phase];
            let k = 1.0 + (i % 7) as f32 * 0.05;
            let mut f = frame(
                lat,
                steer,
                Some([2.5 * k, -3.5 * k, 1.5 * k, -2.0 * k]),
                Some([4000.0 * k, 3500.0 * k, 4500.0 * k, 4200.0 * k]),
                Some([-3.5 * k, -3.25 * k, -2.0 * k, -1.75 * k]),
            );
            f.tyre_aligning_torque = Some([12.5 * k, -11.0 * k, 0.0, 0.0]);
            f.steering_shaft_torque = if phase == 2 { -6.5 * k } else { 4.25 * k };
            f.tyre_slip_speed = Some([0.125 * k, 0.25 * k, f32::NAN, 0.5]);
            f.tyre_grip = Some([1.25, 1.5 * k, 1.0, 0.75]);
            f.tyre_lateral_stiffness = Some([100000.0 * k, 90000.0, 0.0, 85000.5]);
            full.add("Le Mans Ultimate", &f);
        }
        assert_lines(
            &[note, ams2_note, lmu_note, full.note().unwrap_or("no note").to_owned()],
            "grip channels",
        );

        probe.add(
            "ACC",
            &TelemetryData {
                game_state: GameState::IngamePlaying,
                speed: 40.0,
                car_name: "GT3".into(),
                track_name: "Spa".into(),
                local_acceleration: [12.0, 0.0, 0.0],
                ..Default::default()
            },
        );
        assert!(probe.note().is_none(), "another track starts a new note");
    }

    #[test]
    fn nothing_is_measured_in_the_pits_in_a_menu_or_at_walking_pace() {
        let mut probe = GripChannels::new();
        for i in 0..GripChannels::CORNERING_FRAMES * 3 {
            let mut f = frame(12.0, 0.2, Some([4.0; 4]), None, None);
            match i % 3 {
                0 => f.pit_mode = PitMode::InPit,
                1 => f.game_state = GameState::IngamePaused,
                _ => f.speed = 10.0,
            }
            probe.add("ACC", &f);
            f = frame(12.0, 0.2, Some([4.0; 4]), None, None);
            f.viewing_other_car = true;
            probe.add("ACC", &f);
        }
        assert!(probe.note().is_none());
    }
}
