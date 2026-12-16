//! Reads `testdata/<name>.frames`: the raw frames a C# `ParticipantTracker` was given, as
//! `testdata/generator/Frames.cs` writes them (the format is described there).

use std::io::Read;

use pitcrew_core::models::{ParticipantData, PitMode, RaceState, SessionState, TelemetryData};

/// A call of the tracker in the recording.
pub enum Call {
    /// `StartSession(track_length, is_race)`.
    Start { track_length: f32, is_race: bool },
    /// `Update(frame)`: the frame is [`FrameReader::frame`].
    Update,
}

#[derive(Default, Clone)]
struct Car {
    speed: f32,
    distance: f32,
    driven: f64,
}

pub struct FrameReader {
    data: Vec<u8>,
    at: usize,
    dt: f64,
    up: f32,
    down: f32,
    cars: Vec<Car>,
    /// The frame of the last [`Call::Update`], as far as the tracker reads it.
    pub frame: TelemetryData,
    pub updates: usize,
}

pub fn session_state(n: i64) -> SessionState {
    match n {
        1 => SessionState::Practice,
        2 => SessionState::Test,
        3 => SessionState::Qualify,
        4 => SessionState::FormationLap,
        5 => SessionState::Race,
        6 => SessionState::TimeAttack,
        _ => SessionState::Invalid,
    }
}

pub fn race_state(n: i64) -> RaceState {
    match n {
        1 => RaceState::NotStarted,
        2 => RaceState::Racing,
        3 => RaceState::Finished,
        4 => RaceState::Disqualified,
        5 => RaceState::Retired,
        6 => RaceState::DNF,
        _ => RaceState::Invalid,
    }
}

pub fn pit_mode(n: i64) -> PitMode {
    match n {
        1 => PitMode::DrivingIntoPits,
        2 => PitMode::InPit,
        3 => PitMode::DrivingOutOfPits,
        4 => PitMode::InGarage,
        5 => PitMode::DrivingOutOfGarage,
        _ => PitMode::None,
    }
}

impl FrameReader {
    pub fn open(path: &str) -> FrameReader {
        let file = std::fs::File::open(path).unwrap_or_else(|e| panic!("{path}: {e}"));
        let mut data = Vec::new();
        flate2::read::GzDecoder::new(file)
            .read_to_end(&mut data)
            .unwrap_or_else(|e| panic!("{path}: {e}"));
        assert!(data.len() < 64 << 20, "{path}: larger than a recording is");
        assert_eq!(&data[..5], b"PCFR1", "{path}: not a frames file");
        let mut reader = FrameReader {
            data,
            at: 5,
            dt: 0.0,
            up: 0.0,
            down: 0.0,
            cars: Vec::new(),
            frame: TelemetryData::default(),
            updates: 0,
        };
        reader.dt = reader.f64();
        reader.up = reader.f32();
        reader.down = reader.f32();
        reader
    }

    fn byte(&mut self) -> u8 {
        let b = self.data[self.at];
        self.at += 1;
        b
    }

    fn f32(&mut self) -> f32 {
        let bytes: [u8; 4] = self.data[self.at..self.at + 4].try_into().expect("four bytes");
        self.at += 4;
        f32::from_le_bytes(bytes)
    }

    fn f64(&mut self) -> f64 {
        let bytes: [u8; 8] = self.data[self.at..self.at + 8].try_into().expect("eight bytes");
        self.at += 8;
        f64::from_le_bytes(bytes)
    }

    fn varint(&mut self) -> u64 {
        let mut value = 0u64;
        for shift in (0..64).step_by(7) {
            let b = self.byte();
            value |= u64::from(b & 0x7f) << shift;
            if b & 0x80 == 0 {
                break;
            }
        }
        value
    }

    fn whole(&mut self) -> i64 {
        let v = self.varint();
        (v >> 1) as i64 ^ -((v & 1) as i64)
    }

    fn text(&mut self) -> String {
        let length = self.varint() as usize;
        let text = String::from_utf8(self.data[self.at..self.at + length].to_vec()).expect("UTF-8");
        self.at += length;
        text
    }

    /// Where in the tape the next call falls (the number of tape lines before it); `None` at the end.
    pub fn next_position(&self) -> Option<usize> {
        if self.data[self.at] == 0 {
            return None;
        }
        let mut value = 0u64;
        let mut at = self.at + 1;
        for shift in (0..64).step_by(7) {
            let b = self.data[at];
            at += 1;
            value |= u64::from(b & 0x7f) << shift;
            if b & 0x80 == 0 {
                break;
            }
        }
        Some(value as usize)
    }

    fn on_lap(&self, driven: f64) -> f32 {
        let length = f64::from(self.frame.track_length);
        let d = driven % length;
        (if d < 0.0 { d + length } else { d }) as f32
    }

    /// The next call. Only after [`next_position`](Self::next_position) gave a position.
    pub fn next(&mut self) -> Call {
        let tag = self.byte();
        let _position = self.varint();
        if tag == 1 {
            let track_length = self.f32();
            let is_race = self.byte() != 0;
            return Call::Start {
                track_length,
                is_race,
            };
        }
        assert_eq!(tag, 2, "a frames record");
        self.updates += 1;
        for _ in 0..self.varint() {
            let cell = self.varint() as usize;
            if cell < 16 {
                match cell {
                    0 => self.frame.track_length = self.f32(),
                    1 => self.frame.session_state = session_state(self.whole()),
                    2 => self.frame.player_name = self.text(),
                    3 => self.frame.position = self.whole() as i32,
                    4 => {
                        let count = self.whole() as usize;
                        assert!(count <= 256, "participants: {count}");
                        self.frame
                            .participants
                            .resize_with(count, ParticipantData::default);
                        self.cars.resize_with(count, Car::default);
                    }
                    other => panic!("frames cell {other}"),
                }
                continue;
            }
            let (i, k) = ((cell - 16) / 16, (cell - 16) % 16);
            match k {
                0 => self.frame.participants[i].is_active = self.whole() != 0,
                1 => self.frame.participants[i].name = self.text(),
                2 => self.frame.participants[i].vehicle_id = self.text(),
                3 => self.frame.participants[i].car_class = self.text(),
                4 => self.frame.participants[i].race_position = self.whole() as i32,
                5 => self.frame.participants[i].laps_completed = self.whole() as i32,
                6 => self.frame.participants[i].pit_mode = pit_mode(self.whole()),
                7 => self.frame.participants[i].race_state = race_state(self.whole()),
                8 => self.frame.participants[i].fastest_lap_time = self.f32(),
                9 => self.frame.participants[i].last_lap_time = self.f32(),
                other => panic!("frames participant cell {other}"),
            }
        }
        let count = self.cars.len();
        let ops: Vec<u8> = self.data[self.at..self.at + count].to_vec();
        self.at += count;
        for (i, op) in ops.into_iter().enumerate() {
            let mut car = self.cars[i].clone();
            car.speed = match op & 3 {
                0 => car.speed,
                1 => car.speed + self.up,
                2 => car.speed + self.down,
                _ => self.f32(),
            };
            car.driven += f64::from(car.speed) * self.dt;
            car.distance = match op >> 2 {
                0 => car.distance,
                1 => self.on_lap(car.driven),
                2 => self.f32(),
                3 => {
                    car.driven = self.f64();
                    self.on_lap(car.driven)
                }
                other => panic!("frames distance op {other}"),
            };
            let p = &mut self.frame.participants[i];
            p.speed = car.speed;
            p.current_lap_distance = car.distance;
            self.cars[i] = car;
        }
        Call::Update
    }
}
