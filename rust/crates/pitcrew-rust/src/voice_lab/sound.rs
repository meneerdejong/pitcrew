use super::dataset::atomic;
use pitcrew_services::audio::{device::Device, routing::Endpoint};
use std::{
    io::{self, Cursor},
    path::Path,
    sync::{
        atomic::{AtomicU16, Ordering},
        mpsc, Arc, Mutex,
    },
    time::{Duration, Instant},
};

const RATE: u32 = 22050;
const MAX: usize = RATE as usize * 60;
const WINDOW: usize = RATE as usize / 50;
const ROOM_SAMPLES: usize = RATE as usize * 3;
const PAUSE_SAMPLES: usize = RATE as usize * 14 / 10;

fn energy(p: &[i16]) -> f64 {
    (p.iter().map(|n| f64::from(*n).powi(2)).sum::<f64>() / p.len().max(1) as f64).sqrt() / 32768.
}
fn db(v: f64) -> f64 {
    20. * v.max(0.00001).log10()
}

pub struct Take {
    pub samples: Vec<i16>,
    pub issue: Option<&'static str>,
}
impl Take {
    pub fn assess(pcm: Vec<i16>, text: &str) -> Self {
        let levels: Vec<_> = pcm.chunks_exact(WINDOW).map(energy).collect();
        if pcm.len() < RATE as usize / 4 {
            return Self {
                samples: pcm,
                issue: Some("ui.voicelab.take_empty"),
            };
        }
        let mut sorted = levels.clone();
        sorted.sort_by(f64::total_cmp);
        let room = sorted[sorted.len() / 10];
        let loud = sorted[sorted.len() * 9 / 10];
        let voiced = levels.iter().filter(|v| db(**v) > db(room) + 12.).count() as f64 / 50.;
        let words = text.split_whitespace().count();
        let problem =
            if pcm.iter().filter(|v| v.unsigned_abs() >= 32700).count() > RATE as usize / 1000 {
                Some("ui.voicelab.take_clipped")
            } else if db(loud) < -32. {
                Some("ui.voicelab.take_quiet")
            } else if words >= 3 && voiced < words as f64 * 0.12 {
                Some("ui.voicelab.take_short")
            } else if db(room) > -45. || db(loud) - db(room) < 25. {
                Some("ui.voicelab.take_noisy")
            } else {
                None
            };
        let threshold = (room * 4.).max(loud * 0.1);
        let samples = match (
            levels.iter().position(|v| *v > threshold),
            levels.iter().rposition(|v| *v > threshold),
        ) {
            (Some(a), Some(b)) => pcm[(a * WINDOW).saturating_sub(RATE as usize / 4)
                ..((b + 1) * WINDOW + RATE as usize * 35 / 100).min(pcm.len())]
                .to_vec(),
            _ => pcm,
        };
        Self {
            samples,
            issue: problem,
        }
    }
    pub fn can_keep(&self) -> bool {
        matches!(
            self.issue,
            None | Some("ui.voicelab.take_noisy" | "ui.voicelab.take_short")
        )
    }
    pub fn save(&self, path: &Path) -> io::Result<()> {
        if !self.can_keep() {
            return Err(io::Error::other(pitcrew_services::phrases::L::get(
                self.issue.unwrap(),
            )));
        }

        let mut buf = Cursor::new(Vec::new());
        let spec = hound::WavSpec {
            channels: 1,
            sample_rate: RATE,
            bits_per_sample: 16,
            sample_format: hound::SampleFormat::Int,
        };
        {
            let mut out = hound::WavWriter::new(&mut buf, spec).map_err(io::Error::other)?;
            for n in &self.samples {
                out.write_sample(*n).map_err(io::Error::other)?;
            }
            out.finalize().map_err(io::Error::other)?;
        }
        atomic(path, &buf.into_inner())
    }
}

/// Like VoiceLabRecorder.Check, use the quietest tenth of 20 ms RMS windows.
/// A stalled input should never be reported as a quiet room.
pub fn room_noise(pcm: &[i16]) -> Option<(&'static str, f64)> {
    if pcm.len() < ROOM_SAMPLES {
        return None;
    }
    let mut levels: Vec<_> = pcm[..ROOM_SAMPLES]
        .chunks_exact(WINDOW)
        .map(energy)
        .collect();
    levels.sort_by(f64::total_cmp);
    let noise = db(levels[levels.len() / 10]);
    let key = if noise < -55. {
        "room_quiet"
    } else if noise < -45. {
        "room_ok"
    } else {
        "room_noisy"
    };
    Some((key, noise))
}

/// Silence before the first word and short breaths never finish a take.
/// Adapt both thresholds to the quietest part of this take, as in PauseWatch.
struct PauseWatch {
    room: f64,
    heard: bool,
    quiet: usize,
}
impl PauseWatch {
    fn new() -> Self {
        Self {
            room: 1.,
            heard: false,
            quiet: 0,
        }
    }
    fn update(&mut self, level: f64, samples: usize) -> bool {
        self.room = self.room.min(level);
        if level > (self.room * 6.).max(0.02) {
            self.heard = true;
        }
        if !self.heard || level > (self.room * 3.).max(0.008) {
            self.quiet = 0;
        } else {
            self.quiet += samples;
        }
        self.quiet >= PAUSE_SAMPLES
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Capture {
    Room,
    Take { auto_stop: bool },
}
impl Capture {
    fn limit(self) -> usize {
        match self {
            Self::Room => ROOM_SAMPLES,
            Self::Take { .. } => MAX,
        }
    }
    fn append(self, buffer: &mut Vec<i16>, chunk: &[i16], pause: &mut PauseWatch) -> bool {
        let n = chunk.len().min(self.limit() - buffer.len());
        let first = buffer.len() / WINDOW * WINDOW;
        buffer.extend_from_slice(&chunk[..n]);
        // Device callbacks vary in size between platforms. Check complete
        // windows only, including one split across two callbacks.
        buffer.len() == self.limit()
            || (matches!(self, Self::Take { auto_stop: true })
                && buffer[first..]
                    .chunks_exact(WINDOW)
                    .any(|w| pause.update(energy(w), WINDOW)))
    }
}

pub struct Recording {
    pub kind: Capture,
    peak: Arc<AtomicU16>,
    stop: mpsc::SyncSender<()>,
    result: mpsc::Receiver<Vec<i16>>,
}
impl Recording {
    pub fn start(kind: Capture, microphone: Option<Endpoint>) -> Result<Self, &'static str> {
        let (end, done) = mpsc::sync_channel(1);
        let (report, result) = mpsc::channel();
        let pause = end.clone();
        let peak = Arc::new(AtomicU16::new(0));
        let meter = peak.clone();
        std::thread::Builder::new()
            .name("pitcrew-lab-capture".into())
            .spawn(move || {
                let pcm = Arc::new(Mutex::new(Some(Vec::with_capacity(kind.limit()))));
                let sink = pcm.clone();
                let mut watch = PauseWatch::new();
                let mut finished = false;
                let Ok(device) = Device::capture_i16_on(RATE, microphone, move |chunk| {
                    if finished {
                        return;
                    }
                    if let Ok(mut slot) = sink.try_lock() {
                        let Some(buffer) = slot.as_mut() else {
                            return;
                        };
                        let level = chunk.iter().map(|s| s.unsigned_abs()).max().unwrap_or(0);
                        meter.fetch_max(level, Ordering::Relaxed);
                        finished = kind.append(buffer, chunk, &mut watch);
                        if finished {
                            let _ = pause.try_send(());
                        }
                    }
                }) else {
                    return;
                };
                let timeout = if kind == Capture::Room { 4 } else { 60 };
                let _ = done.recv_timeout(Duration::from_secs(timeout));
                drop(device);
                let _ = report.send(pcm.lock().unwrap().take().unwrap());
            })
            .map_err(|_| "ui.voicelab.no_mic")?;
        Ok(Self {
            kind,
            peak,
            stop: end,
            result,
        })
    }
    pub fn peak(&self) -> f32 {
        f32::from(self.peak.swap(0, Ordering::Relaxed)) / 32768.
    }
    pub fn poll(&self) -> Option<Result<Vec<i16>, &'static str>> {
        match self.result.try_recv() {
            Ok(pcm) => Some(Ok(pcm)),
            Err(mpsc::TryRecvError::Disconnected) => Some(Err("ui.voicelab.no_mic")),
            Err(mpsc::TryRecvError::Empty) => None,
        }
    }
    pub fn stop(&self) {
        let _ = self.stop.try_send(());
    }
}
impl Drop for Recording {
    fn drop(&mut self) {
        self.stop();
    }
}

pub struct Player {
    _device: Device,
    end: Instant,
}
impl Player {
    pub fn play(path: &Path) -> io::Result<Self> {
        let mut wav = hound::WavReader::open(path).map_err(io::Error::other)?;
        let spec = wav.spec();
        if wav.duration() > spec.sample_rate.saturating_mul(120)
            || !(8000..=192000).contains(&spec.sample_rate)
            || !(1..=8).contains(&spec.channels)
        {
            return Err(io::Error::other("WAV"));
        }
        let samples: Vec<f32> = match spec.sample_format {
            hound::SampleFormat::Float => wav
                .samples::<f32>()
                .collect::<Result<_, _>>()
                .map_err(io::Error::other)?,
            hound::SampleFormat::Int => {
                let scale = 2f32.powi(i32::from(spec.bits_per_sample) - 1);
                wav.samples::<i32>()
                    .map(|v| v.map(|n| n as f32 / scale))
                    .collect::<Result<_, _>>()
                    .map_err(io::Error::other)?
            }
        };
        let pcm: Vec<_> = samples
            .chunks_exact(usize::from(spec.channels))
            .map(|c| c.iter().sum::<f32>() / f32::from(spec.channels))
            .collect();
        let end = Instant::now()
            + Duration::from_secs_f64(pcm.len() as f64 / f64::from(spec.sample_rate) + 0.1);
        let mut offset = 0;
        let device = Device::playback_f32(spec.sample_rate, move |out| {
            let n = out.len().min(pcm.len() - offset);
            out[..n].copy_from_slice(&pcm[offset..offset + n]);
            out[n..].fill(0.);
            offset += n;
        })
        .map_err(|_| io::Error::other("audio"))?;
        Ok(Self {
            _device: device,
            end,
        })
    }
    pub fn finished(&self) -> bool {
        Instant::now() >= self.end
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn retained_take_is_trimmed_pcm_and_clipping_is_reported() {
        let mut pcm = vec![0; RATE as usize * 3];
        for (i, s) in pcm[RATE as usize..RATE as usize * 2].iter_mut().enumerate() {
            *s = ((i as f32 * 0.12).sin() * 6000.) as i16;
        }
        let take = Take::assess(pcm, "Test line");
        assert!(take.issue.is_none());
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("take.wav");
        take.save(&file).unwrap();
        let wav = hound::WavReader::open(file).unwrap();
        assert_eq!(wav.spec().sample_rate, RATE);
        assert!(wav.duration() > RATE && wav.duration() < 2 * RATE);
        assert_eq!(
            Take::assess(vec![i16::MIN; RATE as usize], "test").issue,
            Some("ui.voicelab.take_clipped")
        );
    }

    #[test]
    fn room_check_is_bounded_and_classifies_the_noise_floor_not_a_single_interruption() {
        assert!(room_noise(&[]).is_none());
        for (sample, key) in [(40, "room_quiet"), (100, "room_ok"), (300, "room_noisy")] {
            let mut buf = Vec::new();
            let mut watch = PauseWatch::new();
            assert!(!Capture::Room.append(&mut buf, &vec![12_000; WINDOW * 3], &mut watch));
            assert!(Capture::Room.append(&mut buf, &vec![sample; ROOM_SAMPLES], &mut watch));
            assert_eq!(buf.len(), ROOM_SAMPLES);
            let (actual, noise) = room_noise(&buf).unwrap();
            assert_eq!(actual, key);
            assert!((noise - db(f64::from(sample) / 32768.)).abs() < 0.01);
        }
    }

    #[test]
    fn auto_stop_waits_for_speech_and_a_full_pause_even_with_fan_noise_and_split_callbacks() {
        for background in [0, 330] {
            let mut pcm = vec![background; WINDOW * 90];
            pcm.extend(vec![15_000; WINDOW * 30]);
            pcm.extend(vec![background; WINDOW * 40]); // a breath, 0.8 s
            pcm.extend(vec![15_000; WINDOW * 30]);
            let stop_at = pcm.len() + PAUSE_SAMPLES;
            pcm.extend(vec![background; PAUSE_SAMPLES + 1000]);
            for auto_stop in [true, false] {
                let mode = Capture::Take { auto_stop };
                let mut buf = Vec::new();
                let mut watch = PauseWatch::new();
                for chunk in pcm.chunks(257) {
                    let stop = mode.append(&mut buf, chunk, &mut watch);
                    assert_eq!(stop, auto_stop && buf.len() >= stop_at);
                    if stop {
                        break;
                    }
                }
                if !auto_stop {
                    assert!(mode.append(&mut buf, &vec![background; MAX], &mut watch));
                    assert_eq!(buf.len(), MAX);
                }
            }
        }
    }

    #[test]
    fn a_bad_retake_cannot_replace_the_previous_recording() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("take.wav");
        std::fs::write(&path, b"existing").unwrap();
        for pcm in [
            vec![],
            vec![i16::MIN; RATE as usize],
            vec![0; RATE as usize],
        ] {
            let take = Take::assess(pcm, "Test line");
            assert!(!take.can_keep());
            assert!(take.save(&path).is_err());
            assert_eq!(std::fs::read(&path).unwrap(), b"existing");
        }
        for key in ["ui.voicelab.take_short", "ui.voicelab.take_noisy"] {
            assert!(Take {
                samples: vec![],
                issue: Some(key)
            }
            .can_keep());
        }
    }
}
