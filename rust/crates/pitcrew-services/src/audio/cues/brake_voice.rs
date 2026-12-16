//! BrakeBeepVoice.cs. The existing mono cue stream is the clock for both the
//! scheduled countdown and the pressure rhythm. No device opens per beep.
use super::RATE;
use pitcrew_core::coaching::{BrakeBeeper, BrakeCountBeep};
use std::f64::consts::TAU;

const SAMPLE_RATE: f32 = RATE as f32;
const FADE: f32 = 1.0 / (0.004 * SAMPLE_RATE);
const DUCK_STEP: f32 = 1.0 / (0.05 * SAMPLE_RATE);

struct Count {
    start: u64,
    end: u64,
    hz: f64,
}

impl Count {
    fn new(start: u64, last: bool) -> Self {
        let duration = if last { 0.16 } else { 0.08 };
        Self {
            start,
            end: start + (duration * SAMPLE_RATE) as u64,
            hz: if last { 1320. } else { 880. },
        }
    }
}

pub(super) struct BrakeVoice {
    counts: Vec<Count>,
    preview: Option<Count>,
    balance: f32,
    position: u64,
    fed_at: u64,
    interval: Option<f32>,
    pulse_start: u64,
    pulse_end: u64,
    next_pulse: u64,
    hz: f64,
    phase: f64,
    envelope: f32,
    duck: f32,
}

impl Default for BrakeVoice {
    fn default() -> Self {
        Self {
            counts: Vec::with_capacity(BrakeBeeper::COUNTS as usize),
            preview: None,
            balance: 1.,
            position: 0,
            fed_at: 0,
            interval: None,
            pulse_start: 0,
            pulse_end: 0,
            next_pulse: 0,
            hz: 660.,
            phase: 0.,
            envelope: 0.,
            duck: 1.,
        }
    }
}

impl BrakeVoice {
    pub(super) fn set_balance(&mut self, balance: f32) {
        self.balance = if balance.is_finite() {
            balance.clamp(0., 2.)
        } else {
            1.
        };
    }

    /// The slider plays the first count immediately. Repeated movements only
    /// extend that count, without feeding the telemetry watchdog or replacing
    /// any upcoming brake points.
    pub(super) fn preview(&mut self) {
        self.preview = Some(Count::new(self.position, false));
    }

    pub(super) fn update(&mut self, counts: &[BrakeCountBeep], interval: Option<f32>) {
        self.fed_at = self.position;
        for count in counts {
            if self.counts.len() == BrakeBeeper::COUNTS as usize {
                break;
            }
            let start = self.position + (count.delay.clamp(0., 1.) * SAMPLE_RATE) as u64;
            let last = count.count >= BrakeBeeper::COUNTS;
            self.counts.push(Count::new(start, last));
        }
        let interval = interval.filter(|iv| iv.is_finite() && (0.0..=1.0).contains(iv));
        if let Some(iv) = interval {
            if self.interval.is_none() {
                self.next_pulse = self.position;
            } else if iv > 0. && self.interval > Some(0.) {
                self.next_pulse = self
                    .next_pulse
                    .min(self.pulse_start + (iv * SAMPLE_RATE) as u64);
            }
        }
        self.interval = interval;
    }

    pub(super) fn stop(&mut self) {
        self.preview = None;
        self.stop_trainer();
    }

    pub(super) fn stop_trainer(&mut self) {
        self.counts.clear();
        self.interval = None;
        self.pulse_end = 0;
    }

    fn frequency(&mut self) -> Option<f64> {
        let p = self.position;
        if let Some(c) = self
            .counts
            .iter()
            .chain(self.preview.iter())
            .find(|c| p >= c.start && p < c.end)
        {
            return Some(c.hz);
        }
        let iv = self.interval?;
        // A paused or closed game may never send another telemetry frame.
        if p - self.fed_at >= u64::from(RATE) / 2 {
            self.interval = None;
            return None;
        }
        if iv > 0. {
            if p >= self.next_pulse {
                self.pulse_start = p;
                self.pulse_end = p + (BrakeBeeper::pulse_length(iv) * SAMPLE_RATE) as u64;
                self.next_pulse = p + (iv * SAMPLE_RATE) as u64;
            }
            if p >= self.pulse_end {
                return None;
            }
        }
        Some(660.)
    }

    pub(super) fn mix(&mut self, out: &mut [f32], volume: f32, ducked: bool) {
        let duck_to = if ducked { 0.3 } else { 1.0 };
        if self.counts.is_empty()
            && self.preview.is_none()
            && self.interval.is_none()
            && self.envelope == 0.
        {
            self.position += out.len() as u64;
            let step = DUCK_STEP * out.len() as f32;
            self.duck += (duck_to - self.duck).clamp(-step, step);
            return;
        }
        let gain = 0.2 * volume.clamp(0., 2.) * self.balance;
        for sample in out {
            if let Some(hz) = self.frequency() {
                self.hz = hz;
                self.envelope = (self.envelope + FADE).min(1.);
            } else {
                self.envelope = (self.envelope - FADE).max(0.);
            }
            self.duck += (duck_to - self.duck).clamp(-DUCK_STEP, DUCK_STEP);
            self.phase += TAU * self.hz / f64::from(RATE);
            if self.phase > TAU {
                self.phase -= TAU;
            }
            if self.envelope > 0. {
                *sample += self.phase.sin() as f32 * self.envelope * self.duck * gain;
            }
            self.position += 1;
        }
        self.counts.retain(|c| c.end > self.position);
        if self
            .preview
            .as_ref()
            .is_some_and(|c| c.end <= self.position)
        {
            self.preview = None;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn peak(signal: &[f32]) -> f32 {
        signal.iter().map(|s| s.abs()).fold(0., f32::max)
    }

    fn tone(signal: &[f32]) -> f32 {
        let cycles = signal
            .windows(2)
            .filter(|s| s[0] <= 0. && s[1] > 0.)
            .count();
        cycles as f32 * SAMPLE_RATE / signal.len() as f32
    }

    #[test]
    fn slider_preview_is_one_first_count_at_the_live_balance_and_coach_volume() {
        for (balance, expected) in [
            (0., 0.),
            (-1., 0.),
            (0.5, 0.08),
            (1., 0.16),
            (2., 0.32),
            (3., 0.32),
            (f32::NAN, 0.16),
        ] {
            let mut voice = BrakeVoice::default();
            voice.set_balance(balance);
            voice.preview();
            voice.stop_trainer(); // pit lane or disabled trainer
            let mut preview = vec![0.; RATE as usize / 5];
            voice.mix(&mut preview, 0.8, false);
            assert!((peak(&preview) - expected).abs() < 0.001);
            assert_eq!(peak(&preview[1900..]), 0.);
            let mut live = BrakeVoice::default();
            live.set_balance(balance);
            live.update(
                &[BrakeCountBeep {
                    count: 1,
                    delay: 0.,
                }],
                None,
            );
            let mut count = vec![0.; preview.len()];
            live.mix(&mut count, 0.8, false);
            assert_eq!(preview, count);
        }
    }

    #[test]
    fn preview_preserves_the_pressure_rhythm_and_does_not_extend_stale_telemetry() {
        let mut v = BrakeVoice::default();
        v.update(
            &[BrakeCountBeep {
                count: 4,
                delay: 0.15,
            }],
            Some(0.),
        );
        for _ in 0..100 {
            v.preview();
        }
        let mut samples = vec![0.; RATE as usize / 2];
        v.mix(&mut samples, 1., false);
        assert!((tone(&samples[100..1700]) - 880.).abs() < 15.);
        assert!((tone(&samples[3600..6500]) - 1320.).abs() < 10.);
        assert!((tone(&samples[7100..10900]) - 660.).abs() < 10.);
        v.preview();
        let mut tail = vec![0.; 4000];
        v.mix(&mut tail, 1., false);
        assert_eq!(peak(&tail[1900..]), 0.);
        v.preview();
        v.stop();
        let mut after_mute = vec![0.; 4000];
        v.mix(&mut after_mute, 1., false);
        assert_eq!(peak(&after_mute), 0.);
    }

    #[test]
    fn balance_also_scales_held_tones_and_preserves_coach_ducking() {
        let mut v = BrakeVoice::default();
        v.update(&[], Some(0.));
        v.set_balance(2.);
        let mut held = vec![0.; 4000];
        v.mix(&mut held, 2., true);
        assert!((peak(&held[1600..]) - 0.24).abs() < 0.001);
        v.set_balance(0.);
        let mut silent = vec![0.; 4000];
        v.mix(&mut silent, 2., false);
        assert_eq!(peak(&silent), 0.);
    }

    #[test]
    fn countdown_is_scheduled_on_samples_and_the_last_count_is_higher_and_longer() {
        let mut v = BrakeVoice::default();
        for count in 1..=4 {
            v.update(&[BrakeCountBeep { count, delay: 0.1 }], None);
            let mut out = vec![0.; RATE as usize / 2];
            for block in out.chunks_mut(256) {
                v.mix(block, 1., false);
            }
            assert_eq!(peak(&out[..2205]), 0.);
            assert!(peak(&out[2205..2210]) < 0.02);
            let hz = if count == 4 { 1320. } else { 880. };
            assert!((tone(&out[2300..3900]) - hz).abs() < 15.);
            assert_eq!(peak(&out[4400..5000]) > 0.19, count == 4);
            assert_eq!(peak(&out[5900..]), 0.);
        }
    }

    #[test]
    fn pressure_pulses_duck_under_speech_and_expire_when_frames_stop() {
        let mut v = BrakeVoice::default();
        v.update(&[], Some(0.1));
        let mut rhythm = vec![0.; 4400];
        v.mix(&mut rhythm, 0.8, false);
        assert!(peak(&rhythm[..900]) > 0.159);
        assert_eq!(peak(&rhythm[1200..2205]), 0.);
        assert!(peak(&rhythm[2300..3100]) > 0.159);
        v.update(&[], Some(0.));
        let mut held = vec![0.; RATE as usize];
        v.mix(&mut held, 1., true);
        assert!((tone(&held[2000..10000]) - 660.).abs() < 3.);
        assert!((peak(&held[2000..10000]) - 0.06).abs() < 0.001);
        assert_eq!(peak(&held[11200..]), 0.);
        v.update(
            &[BrakeCountBeep {
                count: 4,
                delay: 0.1,
            }],
            Some(0.),
        );
        v.stop();
        let mut stopped = vec![0.; 6000];
        v.mix(&mut stopped, 1., false);
        assert_eq!(peak(&stopped), 0.);
    }
}
