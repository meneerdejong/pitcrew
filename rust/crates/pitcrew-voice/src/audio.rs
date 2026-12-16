//! One 48 kHz mono stream per driver. The system audio backend handles device-rate conversion.
use opus1::{Application, Channels, OpusDecoder, OpusEncoder, SampleRate};
use pitcrew_services::audio::device::Device;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::sync::{Arc, Mutex};
use tokio::sync::mpsc;

pub(crate) const FRAME: usize = 960;
pub(crate) type Frame = [i16; FRAME];

pub(crate) fn encode_voice() -> Result<OpusEncoder, ()> {
    OpusEncoder::new(SampleRate::Hz48000, Channels::Mono, Application::Voip).map_err(|_| ())
}

pub(crate) fn decode_voice() -> Result<OpusDecoder, ()> {
    OpusDecoder::new(SampleRate::Hz48000, Channels::Mono).map_err(|_| ())
}

pub(crate) fn microphone(send: mpsc::Sender<(u64, Frame)>, generation: u64) -> Result<Device, ()> {
    let mut frame = [0; FRAME];
    let mut used = 0;
    Device::capture_i16(48_000, move |mut pcm| {
        while !pcm.is_empty() {
            let count = pcm.len().min(FRAME - used);
            frame[used..used + count].copy_from_slice(&pcm[..count]);
            used += count;
            pcm = &pcm[count..];
            if used == FRAME {
                // A slow network must never stall a microphone callback.
                let _ = send.try_send((generation, frame));
                used = 0;
            }
        }
    })
}

#[derive(Default, Clone)]
pub(crate) struct Mixer(Arc<Mutex<Inputs>>);

#[derive(Default)]
struct Inputs {
    queues: BTreeMap<i32, VecDeque<i16>>,
    muted: BTreeSet<i32>,
}

impl Mixer {
    pub(crate) fn open(&self) -> Result<Device, ()> {
        let mix = self.clone();
        Device::playback_i16(48_000, move |out| mix.render(out))
    }

    pub(crate) fn add(&self, user: i32) {
        self.0.lock().unwrap().queues.entry(user).or_default();
    }

    pub(crate) fn clear(&self) {
        self.0.lock().unwrap().queues.clear();
    }

    pub(crate) fn remove(&self, user: i32) {
        self.0.lock().unwrap().queues.remove(&user);
    }

    pub(crate) fn mute(&self, user: i32, muted: bool) {
        let mut inputs = self.0.lock().unwrap();
        if muted {
            inputs.muted.insert(user);
            if let Some(queue) = inputs.queues.get_mut(&user) {
                queue.clear();
            }
        } else {
            inputs.muted.remove(&user);
        }
    }

    pub(crate) fn push(&self, user: i32, samples: &[i16]) {
        let mut inputs = self.0.lock().unwrap();
        if inputs.muted.contains(&user) {
            return;
        }
        if let Some(queue) = inputs.queues.get_mut(&user) {
            queue.extend(samples);
            queue.drain(..queue.len().saturating_sub(FRAME * 12));
        }
    }

    pub(crate) fn render(&self, pcm: &mut [i16]) {
        let Ok(mut inputs) = self.0.try_lock() else {
            pcm.fill(0);
            return;
        };
        for sample in pcm {
            let total: i32 = inputs
                .queues
                .values_mut()
                .filter_map(VecDeque::pop_front)
                .map(i32::from)
                .sum();
            *sample = total.clamp(i16::MIN.into(), i16::MAX.into()) as i16;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn local_mute_discards_queued_audio_and_survives_rejoin_without_affecting_others() {
        let output = Mixer::default();
        output.add(4);
        output.add(7);
        output.push(4, &[4, 4]);
        output.mute(4, true);
        output.remove(4);
        output.add(4);
        output.push(4, &[50, 50]);
        output.push(7, &[7, 7]);
        let mut a = [0; 1];
        output.render(&mut a);
        assert_eq!(a, [7]);
        output.mute(4, false);
        output.push(4, &[4]);
        output.render(&mut a);
        assert_eq!(a, [11]);
    }

    #[test]
    fn conversations_mix_and_departed_speakers_fall_silent() {
        let output = Mixer::default();
        for user in [3, 5] {
            output.add(user);
            output.push(user, &[24_000, 42]);
        }
        let mut a = [0; 1];
        output.render(&mut a);
        assert_eq!(a, [i16::MAX]);
        output.remove(5);
        output.push(5, &[90]);
        output.render(&mut a);
        assert_eq!(a, [42]);
        output.render(&mut a);
        assert_eq!(a, [0]);
    }
}
