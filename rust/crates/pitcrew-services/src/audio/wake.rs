//! Local coach wake words. Only a detected invocation can deliver samples to the local voice-note writer.
mod detection;
mod keywords;
use super::{
    device::Device,
    talk_button::{transcribe_wake, TalkButton},
};
use detection::{models, Detector};
use std::{
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, AtomicU64, Ordering},
        mpsc, Arc,
    },
    thread::{self, JoinHandle},
    time::Duration,
};

const SAMPLE_RATE: i32 = 16_000;
pub fn find_models(data: &Path) -> Option<PathBuf> {
    let mut candidates = vec![data.join("Voices/wake-word"), data.join("wake-word")];
    if let Some(parent) = data.parent() {
        candidates.push(parent.join("PitCrew/Voices/wake-word"));
    }
    for base in [
        std::env::current_exe()
            .ok()
            .and_then(|p| p.parent().map(Path::to_owned)),
        std::env::current_dir().ok(),
    ]
    .into_iter()
    .flatten()
    {
        candidates.extend(base.ancestors().take(8).map(|p| p.join("Voices/wake-word")));
    }
    #[cfg(windows)]
    if let Some(programs) = std::env::var_os("ProgramFiles") {
        candidates.push(PathBuf::from(programs).join("PitCrew/Voices/wake-word"));
    }
    #[cfg(target_os = "linux")]
    candidates.extend([
        PathBuf::from("/opt/pitcrew/Voices/wake-word"),
        PathBuf::from("/usr/share/pitcrew/Voices/wake-word"),
    ]);
    candidates.into_iter().find(|p| models(p).is_some())
}

pub enum WakeEvent {
    Listening,
    Triggered {
        id: u64,
        coach: &'static str,
    },
    Question {
        id: u64,
        coach: &'static str,
        text: String,
        heard: String,
        samples: Vec<f32>,
    },
    Failed(String),
}
pub struct Listener {
    cancel: Arc<AtomicBool>,
    worker: Option<JoinHandle<()>>,
    pub events: mpsc::Receiver<WakeEvent>,
}
impl Listener {
    pub fn start(
        root: PathBuf,
        language: String,
        phrases: [String; 3],
        coach_audio: impl Fn() -> bool + Send + 'static,
    ) -> Self {
        let cancel = Arc::new(AtomicBool::new(false));
        let stop = cancel.clone();
        let (tx, events) = mpsc::sync_channel(4);
        let worker = thread::spawn(move || {
            let run = || -> Result<(), String> {
                let dir = find_models(&root).ok_or("ui.voicenote.wake_word_missing")?;
                if !TalkButton::installed(&root, &language) {
                    return Err("ui.voicenote.wake_word_needs_talkback".into());
                }
                let mut decoder = Detector::new(&dir, &phrases)?;
                if stop.load(Ordering::Acquire) {
                    return Ok(());
                }
                let overflow = Arc::new(AtomicU64::new(0));
                let lost = overflow.clone();
                let (frames, input) = mpsc::sync_channel(24);
                let mic = Device::capture_f32(SAMPLE_RATE as u32, move |chunk| {
                    for samples in chunk.chunks(800) {
                        let generation = lost.load(Ordering::Acquire);
                        if frames.try_send((generation, samples.to_vec())).is_err() {
                            lost.fetch_add(1, Ordering::AcqRel);
                            break;
                        }
                    }
                })
                .map_err(|_| "ui.voicenote.wake_word_mic")?;
                let _device = mic;
                let _ = tx.try_send(WakeEvent::Listening);
                let mut id = 0u64;
                let mut last = 0;
                while !stop.load(Ordering::Acquire) {
                    let (generation, samples) = match input.recv_timeout(Duration::from_millis(80))
                    {
                        Ok(v) => v,
                        Err(mpsc::RecvTimeoutError::Timeout) => continue,
                        Err(_) => return Err("ui.voicenote.wake_word_mic".into()),
                    };
                    let current = overflow.load(Ordering::Acquire);
                    if generation != current {
                        continue;
                    }
                    if last != generation {
                        decoder.reset();
                        last = generation;
                    }
                    let started = decoder.recording().is_some();
                    let completed = decoder.hear(&samples, coach_audio());
                    if !started {
                        if let Some(who) = decoder.recording() {
                            id = id.wrapping_add(1);
                            if tx
                                .try_send(WakeEvent::Triggered {
                                    id,
                                    coach: keywords::NAMES[who],
                                })
                                .is_err()
                            {
                                decoder.reset();
                                continue;
                            }
                        }
                    }
                    if let Some((who, note)) = completed {
                        if stop.load(Ordering::Acquire) {
                            break;
                        }
                        // Transcription failure must not discard a note already dictated to a coach.
                        let heard =
                            transcribe_wake(&root, &language, note.clone()).unwrap_or_default();
                        if !stop.load(Ordering::Acquire) {
                            let text = if heard.trim().is_empty() {
                                String::new()
                            } else {
                                address(&heard, who, &phrases, &language)
                            };
                            let _ = tx.try_send(WakeEvent::Question {
                                id,
                                coach: keywords::NAMES[who],
                                text,
                                heard,
                                samples: note,
                            });
                        }
                        // Transcription may take longer than a capture block. Never join old microphone samples across that delay.
                        overflow.fetch_add(1, Ordering::AcqRel);
                    }
                }
                Ok(())
            };
            if let Err(message) = run() {
                if !stop.load(Ordering::Acquire) {
                    let _ = tx.try_send(WakeEvent::Failed(message));
                }
            }
        });
        Self {
            cancel,
            worker: Some(worker),
            events,
        }
    }
}
impl Drop for Listener {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
        if let Some(handle) = self.worker.take() {
            let _ = handle.join();
        }
    }
}
fn address(heard: &str, index: usize, phrases: &[String; 3], language: &str) -> String {
    use pitcrew_core::coaching::TalkBack;
    let coach = keywords::NAMES[index];
    let phrase = phrases[index].trim();
    let rest = if phrase.is_empty() {
        TalkBack::without_wake_phrase(heard, coach, language)
    } else {
        TalkBack::without_phrase(heard, phrase)
    };
    if rest.is_empty() {
        coach.into()
    } else if TalkBack::coach_spoken_to(&rest, language).is_some() {
        rest
    } else {
        format!("{coach}, {rest}")
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn named_recipient_survives_transcription_but_an_explicit_second_name_wins() {
        let phrases = [String::new(), "my pit radio".into(), String::new()];
        assert_eq!(
            super::address("my pit radio, how much fuel?", 1, &phrases, "en"),
            "Carlo, how much fuel?"
        );
        assert!(
            super::address("hey Jack, Fred, radio check", 0, &phrases, "en").starts_with("Fred")
        );
    }
    #[test]
    #[ignore = "Uses a local licensed wake-word/Whisper installation and custom phrase sample, without a microphone"]
    fn installed_models_spot_only_the_custom_phrase_for_this_coach() {
        use super::*;
        let root = PathBuf::from(std::env::var_os("PITCREW_WAKE_FIXTURE").unwrap());
        let phrases = ["radio Jack".to_owned(), String::new(), String::new()];
        let mut detector = Detector::new(&root.join("wake-word"), &phrases).unwrap();
        for (file, want) in [("sample.wav", 0), ("custom.wav", 1)] {
            detector.reset();
            let mut wav = hound::WavReader::open(root.join(file)).unwrap();
            let data: Vec<_> = wav
                .samples::<i16>()
                .map(|s| f32::from(s.unwrap()) / 32768.)
                .chain(std::iter::repeat_n(0., SAMPLE_RATE as usize * 4))
                .collect();
            let hits = data
                .chunks(800)
                .filter_map(|b| detector.hear(b, false))
                .collect::<Vec<_>>();
            assert_eq!(hits.len(), want, "wrong number of wake words in {file}");
            if let Some((index, samples)) = hits.into_iter().next() {
                assert_eq!(index, 0);
                let heard = transcribe_wake(&root, "en", samples).unwrap();
                assert!(heard.to_lowercase().contains("time"));
            }
        }
    }
    #[test]
    #[ignore = "Uses a local licensed wake-word/Whisper installation and synthetic 16 kHz WAV, without opening a microphone"]
    fn installed_models_spot_and_transcribe_the_reference_audio() {
        use super::*;
        let root = PathBuf::from(
            std::env::var_os("PITCREW_WAKE_FIXTURE").expect("temporary fixture directory"),
        );
        let mut detector = Detector::new(&root.join("wake-word"), &Default::default()).unwrap();
        let mut wav = hound::WavReader::open(root.join("sample.wav")).unwrap();
        assert_eq!(wav.spec().sample_rate, 16000);
        assert_eq!(wav.spec().channels, 1);
        let samples: Vec<_> = wav
            .samples::<i16>()
            .map(|s| f32::from(s.unwrap()) / 32768.)
            .chain(std::iter::repeat_n(0., SAMPLE_RATE as usize * 4))
            .collect();
        let mut hits = Vec::new();
        for block in samples.chunks(800) {
            if let Some(hit) = detector.hear(block, false) {
                hits.push(hit);
            }
        }
        assert_eq!(hits.len(), 1, "expected one wake word");
        let (who, samples) = hits.pop().unwrap();
        assert_eq!(who, 0);
        let heard = transcribe_wake(&root, "en", samples).unwrap();
        assert!(
            heard.to_lowercase().contains("time"),
            "transcription: {heard}"
        );
        println!("{}: {heard}", keywords::NAMES[who]);
    }
}
