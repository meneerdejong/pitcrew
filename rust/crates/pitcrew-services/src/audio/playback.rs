//! Cancellable WAV playback through the selected shared-mode audio endpoint.
use super::device::Device;
use std::{
    io::Cursor,
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc,
    },
    time::{Duration, Instant},
};

pub(super) trait Playback: Send + Sync {
    fn play(
        &self,
        wav: &[u8],
        pitch: f32,
        cancelled: &AtomicBool,
        started: &mut dyn FnMut(),
    ) -> Result<(), String>;
}
pub(super) struct SystemPlayback;
struct Clip {
    rate: u32,
    channels: u16,
    samples: Vec<f32>,
}
fn decode(bytes: &[u8]) -> Result<Clip, String> {
    let mut wav = hound::WavReader::new(Cursor::new(bytes)).map_err(|e| e.to_string())?;
    let spec = wav.spec();
    if spec.channels == 0
        || spec.channels > 32
        || spec.sample_rate == 0
        || spec.bits_per_sample == 0
        || spec.bits_per_sample > 32
    {
        return Err("Invalid WAV format".into());
    }
    let samples = match spec.sample_format {
        hound::SampleFormat::Int => {
            let scale = 2f32.powi(i32::from(spec.bits_per_sample) - 1);
            wav.samples::<i32>()
                .map(|v| v.map(|n| n as f32 / scale))
                .collect::<Result<Vec<_>, _>>()
        }
        hound::SampleFormat::Float => wav.samples::<f32>().collect(),
    }
    .map_err(|e| e.to_string())?;
    Ok(Clip {
        rate: spec.sample_rate,
        channels: spec.channels,
        samples,
    })
}
impl Playback for SystemPlayback {
    fn play(
        &self,
        wav: &[u8],
        pitch: f32,
        cancelled: &AtomicBool,
        started: &mut dyn FnMut(),
    ) -> Result<(), String> {
        if cancelled.load(Ordering::Acquire) {
            return Ok(());
        }
        let mut clip = decode(wav)?;
        super::pitch::shift(
            &mut clip.samples,
            usize::from(clip.channels),
            pitch,
            cancelled,
        );
        let duration = Duration::from_secs_f64(
            clip.samples.len() as f64 / f64::from(clip.rate) / f64::from(clip.channels),
        );
        if clip.samples.is_empty() || cancelled.load(Ordering::Acquire) {
            return Ok(());
        }
        // Both events fit even if a short clip finishes before this thread runs.
        // Never lock the coach queue or build strings in the device callback.
        enum Event {
            Started,
            Finished,
        }
        let (events, rx) = mpsc::sync_channel(2);
        let mut announced = false;
        let mut cursor = 0;
        let mut notified = false;
        let _stream = Device::coach_output(clip.rate, u32::from(clip.channels), move |out| {
            let count = out.len().min(clip.samples.len() - cursor);
            out[..count].copy_from_slice(&clip.samples[cursor..cursor + count]);
            out[count..].fill(0.);
            if !announced
                && super::routing::gain(super::routing::Level::Coach) > 0.
                && out[..count].iter().any(|sample| sample.abs() > 0.0005)
            {
                let _ = events.try_send(Event::Started);
                announced = true;
            }
            cursor += count;
            // Wait one callback beyond the last submitted samples so the tail reaches the backend.
            if count == 0 && !notified {
                let _ = events.try_send(Event::Finished);
                notified = true;
            }
        })
        .map_err(|_| crate::phrases::L::get("ui.sound.stalled"))?;
        let deadline = Instant::now() + duration + Duration::from_secs(8);
        while !cancelled.load(Ordering::Acquire) {
            match rx.recv_timeout(Duration::from_millis(10)) {
                Ok(Event::Started) => started(),
                Ok(Event::Finished) => {
                    std::thread::sleep(Duration::from_millis(20));
                    break;
                }
                Err(mpsc::RecvTimeoutError::Disconnected) => {
                    return Err(crate::phrases::L::get("ui.sound.stalled"))
                }
                _ if Instant::now() > deadline => {
                    return Err(crate::phrases::L::get("ui.sound.stalled"))
                }
                _ => (),
            }
        }
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    #[ignore = "requires a default audio output"]
    fn default_device_plays_a_short_silent_clip() {
        let mut bytes = Cursor::new(Vec::new());
        let spec = hound::WavSpec {
            channels: 1,
            sample_rate: 8000,
            bits_per_sample: 16,
            sample_format: hound::SampleFormat::Int,
        };
        let mut writer = hound::WavWriter::new(&mut bytes, spec).unwrap();
        for _ in 0..800 {
            writer.write_sample(0i16).unwrap();
        }
        writer.finalize().unwrap();
        let bytes = bytes.into_inner();
        // Several opens and closes: each one built the native context and device that overran the heap before
        // native/audio_shim.c (10 December 2026).
        for _ in 0..5 {
            SystemPlayback
                .play(&bytes, 1., &AtomicBool::new(false), &mut || {
                    panic!("silent clip")
                })
                .unwrap();
        }
    }

    #[test]
    fn playback_decodes_samples_and_rejects_an_incomplete_recording() {
        let mut bytes = Cursor::new(Vec::new());
        let spec = hound::WavSpec {
            channels: 1,
            sample_rate: 8000,
            bits_per_sample: 16,
            sample_format: hound::SampleFormat::Int,
        };
        let mut w = hound::WavWriter::new(&mut bytes, spec).unwrap();
        for v in [-20_000i16, 0, 20_000] {
            w.write_sample(v).unwrap();
        }
        w.finalize().unwrap();
        let bytes = bytes.into_inner();
        let clip = decode(&bytes).unwrap();
        assert_eq!(clip.samples, [-20000.0 / 32768.0, 0., 20000.0 / 32768.0]);
        assert!(decode(&bytes[..bytes.len() - 1]).is_err());
    }
}
