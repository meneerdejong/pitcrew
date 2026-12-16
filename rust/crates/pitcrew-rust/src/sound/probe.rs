//! Settings → Sound. The capture callback publishes only a peak value. Device
//! selection and gain follow the same streams as voice chat, with no network path.
use super::*;
use pitcrew_services::audio::device::Device;
use std::sync::{
    atomic::{AtomicU16, Ordering},
    mpsc, Arc,
};

const RATE: u32 = 48_000;
fn peak(input: &[i16]) -> u16 {
    input
        .iter()
        .map(|sample| sample.unsigned_abs())
        .max()
        .unwrap_or_default()
}

fn tone(out: &mut [i16], cursor: &mut u32) {
    for s in out {
        if *cursor >= RATE {
            *s = 0;
            continue;
        }
        let phase = *cursor as f32 * (std::f32::consts::TAU * 440. / RATE as f32);
        *s = (phase.sin() * (0.30 * i16::MAX as f32)).round() as i16;
        *cursor += 1;
    }
}

struct Probe {
    mic: bool,
    level: Arc<AtomicU16>,
    // Dropping the sender also cancels a test while the device is opening.
    _live: mpsc::Sender<()>,
    task: JoinHandle<Result<(), ()>>,
}
impl Probe {
    fn start(mic: bool) -> Self {
        let (_live, rx) = mpsc::channel();
        let level = Arc::new(AtomicU16::new(0));
        let current = level.clone();
        let task = std::thread::spawn(move || {
            if mic {
                let _device = Device::capture_i16(RATE, move |input| {
                    current.fetch_max(peak(input), Ordering::Relaxed);
                })?;
                let _ = rx.recv();
            } else {
                let mut cursor = 0;
                let _device = Device::playback_i16(RATE, move |out| tone(out, &mut cursor))?;
                let _ = rx.recv_timeout(Duration::from_millis(1150));
            }
            Ok(())
        });
        Self {
            mic,
            level,
            _live,
            task,
        }
    }
}
#[derive(Default)]
pub(super) struct Tests {
    active: Option<Probe>,
    failure: Option<bool>,
    level: f32,
}
impl Tests {
    pub fn mic(&self) -> bool {
        self.active.as_ref().is_some_and(|p| p.mic)
    }
    pub fn stop(&mut self) {
        *self = Default::default();
    }
    pub fn control(&mut self, ui: &mut egui::Ui, mic: bool, available: bool) {
        if self.active.as_ref().is_some_and(|p| p.task.is_finished()) {
            let finished = self.active.take().unwrap();
            if !matches!(finished.task.join(), Ok(Ok(()))) {
                self.failure = Some(finished.mic);
            }
            self.level = 0.;
        }
        let active = self.active.as_ref().is_some_and(|p| p.mic == mic);
        let key = if active && mic {
            "ui.voice.stop_test"
        } else if mic {
            "x.test_2"
        } else {
            "x.test_3"
        };
        if style::grey(ui, L::get(key), 10., available || active).clicked() {
            self.stop();
            if !active {
                self.active = Some(Probe::start(mic));
            }
        }
        if let Some(p) = self.active.as_ref().filter(|p| p.mic == mic) {
            ui.ctx().request_repaint_after(Duration::from_millis(40));
            if mic {
                self.level =
                    (p.level.swap(0, Ordering::Relaxed) as f32 / 32768.).max(self.level * 0.9);
                ui.add(
                    egui::ProgressBar::new(self.level)
                        .desired_width(ui.available_width())
                        .desired_height(7.)
                        .fill(style::TEAL),
                );
            } else {
                ui.spinner();
            }
        }
        if self.failure == Some(mic) {
            let error = if mic {
                L::get("ui.voicelab.no_mic")
            } else {
                L::get_args("ui.voice.error", &[L::get("x.speaker").into()])
            };
            style::colored(ui, error, 10., style::RED);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn mic_meter_handles_negative_full_scale_and_silence() {
        assert_eq!(peak(&[]), 0);
        assert_eq!(peak(&[0; 512]), 0);
        assert_eq!(peak(&[-18, 6, 9]), 18);
        assert_eq!(peak(&[0, i16::MIN]), 32768);
    }
    #[test]
    fn tone_ends_after_one_second_across_device_callbacks() {
        let mut samples = vec![7; RATE as usize + 500];
        let mut cursor = 0;
        for out in samples.chunks_mut(271) {
            tone(out, &mut cursor);
        }
        assert_eq!(cursor, RATE);
        assert!(samples[RATE as usize..].iter().all(|&s| s == 0));
        let crossings = samples
            .windows(2)
            .filter(|pair| pair[0] <= 0 && pair[1] > 0)
            .count();
        assert_eq!(crossings, 440);
        assert!((9800..=9831).contains(&peak(&samples)));
    }
}
