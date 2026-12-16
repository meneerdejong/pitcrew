//! Jack's countdown is mixed into an already running device, ahead of the speech queue.
mod brake_voice;
use super::device::Device;
use crate::engine::stand_ins::CuePlayer;
use crate::phrases::{corner_coach_voice::CueStart, CoachSpeech, CueClip, CuePlayback};
use brake_voice::BrakeVoice;
use pitcrew_core::coaching::BrakeCountBeep;
use std::io::Cursor;
use std::sync::{mpsc, Arc, Mutex};
use std::time::{Duration, Instant};

const RATE: u32 = 22_050;
const MAX_CLIPS: usize = 12;
const MAX_GAP: Duration = Duration::from_millis(500);

struct Playing {
    sound: Arc<Vec<f32>>,
    cursor: usize,
    start: Option<Arc<CueStart>>,
}

#[derive(Default)]
struct Mix {
    playing: Vec<Playing>,
    incoming: Option<mpsc::Receiver<(Instant, Playing)>>,
    brake: BrakeVoice,
    volume: f32,
    preview: Option<Instant>,
    last_render: Option<Instant>,
}

impl Mix {
    fn clear_clips(&mut self) {
        self.playing.clear();
        if let Some(rx) = &self.incoming {
            for _ in rx.try_iter().take(MAX_CLIPS) {}
        }
    }

    fn receive_clips(&mut self, now: Instant) {
        if let Some(rx) = &self.incoming {
            for (sent, clip) in rx.try_iter().take(MAX_CLIPS) {
                if self.playing.len() < MAX_CLIPS && now.saturating_duration_since(sent) < MAX_GAP {
                    self.playing.push(clip);
                }
            }
        }
    }

    fn render(&mut self, out: &mut [f32]) {
        out.fill(0.);
        // The device clock stops during a disconnect. A countdown or corner
        // instruction from before the gap is no longer safe to play on reconnect.
        let now = Instant::now();
        if self
            .last_render
            .replace(now)
            .is_some_and(|t| now.duration_since(t) > MAX_GAP)
        {
            self.clear_clips();
            self.brake.stop();
        } else {
            self.receive_clips(now);
        }
        for clip in &mut self.playing {
            let count = (clip.sound.len() - clip.cursor).min(out.len());
            let samples = &clip.sound[clip.cursor..clip.cursor + count];
            if clip.start.is_some() && samples.iter().any(|s| (s * self.volume).abs() > 0.0005) {
                if let Some(start) = clip.start.take() {
                    start.mark(now);
                }
            }
            for (out, sample) in out.iter_mut().zip(samples) {
                *out += sample * self.volume;
            }
            clip.cursor += count;
        }
        self.playing.retain(|c| c.cursor < c.sound.len());
        super::mark_game_duck_audio(out);
        // A preview requested during startup should sound on the first callback.
        // Never replay it after a long audio outage.
        if self
            .preview
            .take()
            .is_some_and(|t| t.elapsed() < Duration::from_secs(1))
        {
            self.brake.preview();
        }
        self.brake.mix(out, self.volume, super::game_duck_audible());
        for v in out {
            *v = v.clamp(-1., 1.);
        }
    }
}

#[derive(Default)]
struct Output {
    device: Option<Device>,
    opening: Option<mpsc::Receiver<bool>>,
    failed: Option<Instant>,
}

impl Output {
    fn ready(&mut self) -> bool {
        if let Some(rx) = &self.opening {
            match rx.try_recv() {
                Err(mpsc::TryRecvError::Empty) => return false,
                Ok(true) => self.failed = None,
                Ok(false) | Err(mpsc::TryRecvError::Disconnected) => {
                    self.device = None;
                    self.failed = Some(Instant::now());
                }
            }
            self.opening = None;
        }
        self.device.is_some()
    }

    fn retry_due(&self) -> bool {
        self.device.is_none()
            && self.opening.is_none()
            && self
                .failed
                .is_none_or(|t| t.elapsed() >= Duration::from_secs(5))
    }
}

pub struct CueOutput {
    speech: Arc<dyn CoachSpeech>,
    output: Mutex<Output>,
    mix: Arc<Mutex<Mix>>,
    clips: mpsc::SyncSender<(Instant, Playing)>,
}

impl CueOutput {
    pub fn new(speech: Arc<dyn CoachSpeech>) -> Self {
        let (clips, incoming) = mpsc::sync_channel(MAX_CLIPS);
        Self {
            clips,
            speech,
            output: Mutex::default(),
            mix: Arc::new(Mutex::new(Mix {
                volume: 0.8,
                playing: Vec::with_capacity(MAX_CLIPS),
                incoming: Some(incoming),
                ..Default::default()
            })),
        }
    }

    pub fn brake_frame(&self, counts: &[BrakeCountBeep], interval: Option<f32>) {
        if !self.speech.tones_available() || !self.open() {
            self.stop_brakes();
            return;
        }
        let volume = self.speech.volume().clamp(0., 2.);
        let mut queue = self.mix.lock().unwrap();
        queue.volume = volume;
        queue.brake.update(counts, interval);
    }

    /// Relative to the coach slider, from 0 (silent) to 2 (200%).
    pub fn set_brake_beep_volume(&self, balance: f32) {
        self.mix.lock().unwrap().brake.set_balance(balance);
    }

    /// One count on the coach output, also available before starting a game.
    pub fn preview_brake_beep(&self) {
        if !self.speech.tones_available() {
            return;
        }
        self.open();
        let volume = self.speech.volume().clamp(0., 2.);
        let mut queue = self.mix.lock().unwrap();
        queue.volume = volume;
        queue.preview = Some(Instant::now());
    }

    /// Stop the telemetry tones. The volume slider is usable in the pits and
    /// when the trainer is switched off. Muting or stop_all silences both.
    pub fn stop_brakes(&self) {
        self.mix.lock().unwrap().brake.stop_trainer();
    }

    fn enqueue(&self, clip: &CueClip, caption: Option<(&str, &str)>) {
        let Ok(sound) = clip.sound.clone().downcast::<Vec<f32>>() else {
            return;
        };
        let start = caption.and_then(|(coach, text)| self.speech.watch_cue(coach, text));
        // A callback already filling an audio buffer must neither block the
        // recorder nor swallow the next countdown word. Hand it off for the next buffer.
        let _ = self.clips.try_send((
            Instant::now(),
            Playing {
                sound,
                cursor: 0,
                start,
            },
        ));
    }

    fn open(&self) -> bool {
        let mut current = self.output.lock().unwrap();
        if current.ready() {
            return true;
        }
        if !current.retry_due() {
            return false;
        }
        let mix = Arc::downgrade(&self.mix);
        let speech = Arc::downgrade(&self.speech);
        let started = Device::cue_output(RATE, move |out| {
            let (Some(mix), Some(speech)) = (mix.upgrade(), speech.upgrade()) else {
                out.fill(0.);
                return;
            };
            let Ok(mut queue) = mix.try_lock() else {
                out.fill(0.);
                return;
            };
            if !speech.speech_available() {
                queue.clear_clips();
                if !speech.tones_available() {
                    queue.preview = None;
                    queue.brake.stop();
                }
            }
            queue.render(out);
        });
        match started {
            Ok((device, result)) => {
                current.device = Some(device);
                current.opening = Some(result);
            }
            Err(()) => current.failed = Some(Instant::now()),
        }
        current.ready()
    }
}

impl CuePlayback for CueOutput {
    fn ensure_started(&self, _: i32) {
        if self.speech.speech_available() {
            self.open();
        }
    }

    fn set_volume(&self, volume: f32) {
        self.mix.lock().unwrap().volume = volume.clamp(0., 2.);
    }
    fn ready(&self) -> bool {
        self.speech.speech_available() && self.open()
    }
    fn play(&self, clip: &CueClip) {
        if self.ready() {
            self.enqueue(clip, None);
        }
    }
    fn play_spoken(&self, clip: &CueClip, coach: &str, text: &str) {
        if self.ready() {
            self.enqueue(clip, Some((coach, text)));
        }
    }
    fn load(&self, bytes: &[u8]) -> Option<CueClip> {
        // Only Jack's recorded countdown words enter this cache. The synthesized
        // brake trainer tones have their own oscillator and never pass through it.
        let mut clip = decode(bytes)?;
        let sound = Arc::get_mut(&mut clip.sound)?.downcast_mut::<Vec<f32>>()?;
        super::pitch::shift(
            sound,
            1,
            super::routing::voice("Jack").1,
            &std::sync::atomic::AtomicBool::new(false),
        );
        Some(clip)
    }
}

impl CuePlayer for CueOutput {
    fn stop_all(&self) {
        let mut queue = self.mix.lock().unwrap();
        queue.clear_clips();
        queue.preview = None;
        queue.brake.stop();
    }
}

fn decode(bytes: &[u8]) -> Option<CueClip> {
    let mut wav = hound::WavReader::new(Cursor::new(bytes)).ok()?;
    let format = wav.spec();
    let rate = format.sample_rate;
    let channels = usize::from(format.channels);
    if rate == 0 || channels == 0 || wav.duration() > rate.saturating_mul(60) {
        return None;
    }
    let samples: Vec<f32> = match format.sample_format {
        hound::SampleFormat::Float => wav.samples::<f32>().collect::<Result<_, _>>().ok()?,
        hound::SampleFormat::Int => {
            let scale = 2f32.powi(i32::from(format.bits_per_sample) - 1);
            wav.samples::<i32>()
                .map(|n| n.map(|n| n as f32 / scale))
                .collect::<Result<_, _>>()
                .ok()?
        }
    };
    let mono: Vec<f32> = samples
        .chunks_exact(channels)
        .map(|s| s.iter().sum::<f32>() / channels as f32)
        .collect();
    let count = mono.len() as u64 * u64::from(RATE) / u64::from(rate);
    let mut aligned = Vec::with_capacity(count as usize);
    for i in 0..count {
        let pos = i * u64::from(rate);
        let index = (pos / u64::from(RATE)) as usize;
        let fraction = (pos % u64::from(RATE)) as f32 / RATE as f32;
        let left = mono[index];
        aligned.push(left + (mono.get(index + 1).copied().unwrap_or(left) - left) * fraction);
    }
    let threshold = aligned.iter().fold(0f32, |peak, s| peak.max(s.abs())) * 0.01;
    let first = aligned.iter().position(|v| v.abs() > threshold)?;
    let last = aligned.iter().rposition(|v| v.abs() > threshold)?;
    if last <= first {
        return None;
    }
    let from = first.saturating_sub((RATE * 30 / 1000) as usize);
    let end = (last + 1 + (RATE * 80 / 1000) as usize).min(aligned.len());
    let sound = aligned[from..end].to_vec();
    Some(CueClip {
        duration: sound.len() as f32 / RATE as f32,
        sound: Arc::new(sound),
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn a_timed_clip_reports_only_its_first_audible_frame() {
        let start = Arc::new(CueStart::new());
        let mut mix = Mix {
            volume: 0.,
            playing: vec![Playing {
                sound: Arc::new(vec![1., 0., 0.6, 0.8]),
                cursor: 0,
                start: Some(start.clone()),
            }],
            ..Default::default()
        };
        let mut out = [0.];
        mix.render(&mut out); // volume zero
        assert!(start.played().is_none());
        mix.volume = 0.5;
        mix.render(&mut out); // silence in the clip
        assert!(start.played().is_none());
        mix.render(&mut out);
        assert_eq!(out, [0.3]);
        let played = start.played().unwrap();
        mix.render(&mut out);
        assert_eq!(start.played(), Some(played));
        assert!(mix.playing.is_empty());
    }

    #[test]
    fn muted_cancelled_and_unlabelled_cues_leave_no_voice_note() {
        let speech = super::super::Speech::without_local("en").unwrap();
        let cues = CueOutput::new(speech.clone());
        let since = Instant::now();
        let clip = CueClip {
            duration: 0.1,
            sound: Arc::new(vec![0.5f32; 2]),
        };
        let caption = Some(("Jack", "Turn 3"));
        // Directly drive the mixer with no device, microphone or speech model.
        cues.enqueue(&clip, caption);
        cues.stop_all();
        cues.enqueue(&clip, None);
        cues.mix.lock().unwrap().render(&mut [0.; 2]);
        cues.set_volume(0.);
        cues.enqueue(&clip, caption);
        cues.mix.lock().unwrap().render(&mut [0.; 2]);
        assert!(speech.recent_lines(since).is_empty());
        cues.set_volume(1.);
        cues.enqueue(&clip, caption);
        assert!(speech.recent_lines(since).is_empty());
        cues.mix.lock().unwrap().render(&mut [0.; 2]);
        let recent = speech.recent_lines(since);
        assert_eq!(recent.len(), 1);
        assert_eq!(recent[0].coach, "Jack");
        assert_eq!(recent[0].text, "Turn 3");
        assert!(speech.recent_lines(Instant::now()).is_empty());
    }

    #[test]
    fn stalled_mixer_and_busy_speech_queue_cannot_block_enqueue() {
        let speech = super::super::Speech::without_local("en").unwrap();
        let cues = CueOutput::new(speech.clone());
        let clip = CueClip {
            duration: 0.1,
            sound: Arc::new(vec![0.5f32; 2]),
        };
        let caption = Some(("Jack", "Brake"));
        let _busy = speech.queue.0.lock().unwrap();
        let _note_reader = speech.history.lock().unwrap();
        let held = cues.mix.lock().unwrap();
        cues.enqueue(&clip, caption);
        assert!(held.playing.is_empty());
        drop(held);
        let mut out = [0.; 2];
        cues.mix.lock().unwrap().render(&mut out);
        assert!(
            out[0] > 0.,
            "the next callback still receives the queued clip"
        );
        for _ in 0..100 {
            cues.enqueue(&clip, caption);
        }
        drop(_note_reader);
        drop(_busy);
        let mut mix = cues.mix.lock().unwrap();
        mix.receive_clips(Instant::now());
        assert_eq!(mix.playing.len(), MAX_CLIPS);
    }

    #[test]
    fn late_first_callback_drops_old_words_before_they_can_reach_notes() {
        let speech = super::super::Speech::without_local("en").unwrap();
        let cues = CueOutput::new(speech.clone());
        let since = Instant::now();
        let clip = CueClip {
            duration: 0.1,
            sound: Arc::new(vec![0.5f32; 2]),
        };
        cues.enqueue(&clip, Some(("Jack", "Brake")));
        let mut mix = cues.mix.lock().unwrap();
        mix.receive_clips(Instant::now() + MAX_GAP);
        let mut out = [0.; 2];
        mix.render(&mut out);
        assert_eq!(out, [0.; 2]);
        assert!(speech.recent_lines(since).is_empty());
    }

    #[test]
    fn trims_resamples_mixes_and_finishes_a_stereo_cue() {
        let mut bytes = Cursor::new(Vec::new());
        let mut wav = hound::WavWriter::new(
            &mut bytes,
            hound::WavSpec {
                channels: 2,
                sample_rate: 44100,
                bits_per_sample: 16,
                sample_format: hound::SampleFormat::Int,
            },
        )
        .unwrap();
        for i in 0..44_100 {
            wav.write_sample::<i16>(if (11025..22050).contains(&i) { 8192 } else { 0 })
                .unwrap();
            wav.write_sample::<i16>(0).unwrap();
        }
        wav.finalize().unwrap();
        let cue = decode(&bytes.into_inner()).unwrap();
        assert!((cue.duration - 0.36).abs() < 0.001);
        let mut mix = Mix {
            playing: vec![Playing {
                sound: cue.sound.downcast().unwrap(),
                cursor: 0,
                start: None,
            }],
            volume: 0.8,
            ..Default::default()
        };
        let mut output = vec![0.; RATE as usize];
        mix.render(&mut output);
        assert!(mix.playing.is_empty());
        assert_eq!(output[0], 0.);
        assert!((output[1000] - 0.1).abs() < 0.001);
        assert_eq!(output[10_000], 0.);
    }
    #[test]
    fn pending_audio_cannot_hold_up_the_next_telemetry_frame_or_shutdown() {
        let speech = super::super::Speech::without_local("en").unwrap();
        let cues = CueOutput::new(speech);
        // Model the reply channel of an audio host that never reports ready.
        let (ready, pending) = mpsc::sync_channel(1);
        cues.output.lock().unwrap().opening = Some(pending);
        let (progress, result) = mpsc::sync_channel(1);
        let recorder = std::thread::spawn(move || {
            for _ in 0..1070 {
                cues.brake_frame(&[], Some(0.25));
            }
            cues.preview_brake_beep();
            assert!(cues.output.lock().unwrap().opening.is_some());
            assert!(cues.mix.lock().unwrap().preview.is_some());
            cues.stop_all();
            assert!(cues.mix.lock().unwrap().preview.is_none());
            drop(cues);
            progress.send(()).unwrap();
        });
        let progressed = result.recv_timeout(Duration::from_secs(2)).is_ok();
        drop(ready);
        recorder.join().unwrap();
        assert!(
            progressed,
            "a driver response was required for telemetry to advance"
        );
    }

    #[test]
    fn a_failed_or_disconnected_open_enters_cooldown_without_a_retry_storm() {
        for failure in [Some(false), None] {
            let (tx, rx) = mpsc::sync_channel(1);
            let mut out = Output {
                opening: Some(rx),
                ..Default::default()
            };
            assert!(!out.ready());
            assert!(!out.retry_due());
            if let Some(ok) = failure {
                tx.send(ok).unwrap();
            }
            drop(tx);
            assert!(!out.ready());
            assert!(out.opening.is_none());
            assert!(!out.retry_due());
            out.failed = Some(Instant::now() - Duration::from_secs(6));
            assert!(out.retry_due());
        }
    }

    #[test]
    fn preview_plays_on_first_callback_but_expires_if_audio_was_stalled() {
        for (elapsed, audible) in [(0, true), (2, false)] {
            let mut mix = Mix {
                volume: 0.8,
                preview: Some(Instant::now() - Duration::from_secs(elapsed)),
                ..Default::default()
            };
            let mut out = [0.; 2048];
            mix.render(&mut out);
            assert_eq!(out.iter().any(|v| v.abs() > 0.01), audible);
            assert!(mix.preview.is_none());
        }
    }
    #[test]
    fn reconnect_discards_old_counts_and_spoken_clips_and_accepts_new_ones() {
        let mut mix = Mix {
            volume: 1.,
            last_render: Some(Instant::now() - Duration::from_secs(2)),
            playing: vec![Playing {
                sound: Arc::new(vec![0.4; 1200]),
                cursor: 0,
                start: None,
            }],
            ..Default::default()
        };
        mix.brake.preview();
        let mut out = [0.; 800];
        mix.render(&mut out);
        assert!(out.iter().all(|v| *v == 0.));
        assert!(mix.playing.is_empty());
        mix.preview = Some(Instant::now());
        mix.render(&mut out);
        assert!(out.iter().any(|v| v.abs() > 0.01));
    }
}
