use super::{keywords, SAMPLE_RATE};
use sherpa_onnx::{
    KeywordSpotter, KeywordSpotterConfig, OnlineStream, VadModelConfig, VoiceActivityDetector,
};
use std::collections::VecDeque;
use std::path::{Path, PathBuf};

pub(super) fn models(dir: &Path) -> Option<[PathBuf; 3]> {
    if !["tokens.txt", "keywords.txt", "silero_vad.onnx"]
        .iter()
        .all(|s| dir.join(s).is_file())
    {
        return None;
    }
    let mut files = std::fs::read_dir(dir)
        .ok()?
        .filter_map(Result::ok)
        .map(|p| p.path())
        .collect::<Vec<_>>();
    files.sort_by_key(|p| {
        (
            !p.file_name()
                .unwrap_or_default()
                .to_string_lossy()
                .contains("int8"),
            p.clone(),
        )
    });
    let file = |part: &str| {
        files
            .iter()
            .find(|p| {
                let n = p.file_name().unwrap_or_default().to_string_lossy();
                n.starts_with(part) && n.ends_with(".onnx") && p.is_file()
            })
            .cloned()
    };
    Some([file("encoder")?, file("decoder")?, file("joiner")?])
}
const RATE: usize = SAMPLE_RATE as usize;
struct Note {
    who: usize,
    samples: Vec<f32>,
    started: usize,
    last_voice: Option<usize>,
}
#[derive(Default)]
struct Capture {
    total: usize,
    roll: VecDeque<f32>,
    active: Option<Note>,
    speech_started: Option<usize>,
    speaking: bool,
}
impl Capture {
    fn hear(
        &mut self,
        chunk: &[f32],
        speech: bool,
        keyword: Option<&str>,
        coach: bool,
    ) -> Option<(usize, Vec<f32>)> {
        self.total = self.total.saturating_add(chunk.len());
        if speech && !self.speaking {
            self.speech_started = Some(self.total);
        }
        self.speaking = speech;
        let mut done = None;
        if let Some(note) = self.active.as_mut() {
            let limit = RATE * 10 - note.samples.len().min(RATE * 10);
            note.samples
                .extend_from_slice(&chunk[..chunk.len().min(limit)]);
            if speech && !coach {
                note.last_voice = Some(self.total);
            }
            if note
                .last_voice
                .is_some_and(|t| self.total.saturating_sub(t) > RATE * 8 / 10)
                || note.last_voice.is_none() && self.total.saturating_sub(note.started) > RATE * 3
                || self.total.saturating_sub(note.started) >= RATE * 8
            {
                let ended = self.active.take().unwrap();
                done = Some((ended.who, ended.samples));
            }
        } else if !coach {
            if let Some(raw) = keyword {
                let (name, bare) = raw
                    .strip_suffix("-start")
                    .map_or((raw, false), |n| (n, true));
                if let Some(who) = keywords::NAMES.iter().position(|n| *n == name).filter(|_| {
                    !bare
                        || self
                            .speech_started
                            .is_some_and(|t| self.total.saturating_sub(t) <= RATE * 3 / 2)
                }) {
                    // Include the block that completed the wake, even when the question follows in the same breath.
                    let mut samples = self.roll.iter().copied().collect::<Vec<_>>();
                    samples.extend_from_slice(chunk);
                    self.active = Some(Note {
                        who,
                        samples,
                        started: self.total,
                        last_voice: speech.then_some(self.total),
                    });
                }
            }
        }
        if !coach {
            let keep = RATE * 2;
            if chunk.len() >= keep {
                self.roll.clear();
                self.roll.extend(&chunk[chunk.len() - keep..]);
            } else {
                let excess = self
                    .roll
                    .len()
                    .saturating_add(chunk.len())
                    .saturating_sub(keep);
                self.roll.drain(..excess);
                self.roll.extend(chunk);
            }
        } else {
            self.roll.clear();
        }
        done
    }
}
pub(super) struct Detector {
    spotter: KeywordSpotter,
    stream: OnlineStream,
    vad: VoiceActivityDetector,
    capture: Capture,
    muted: bool,
}
impl Detector {
    pub fn new(dir: &Path, phrases: &[String; 3]) -> Result<Self, String> {
        let missing = || "ui.voicenote.wake_word_missing".to_owned();
        #[cfg(windows)]
        super::super::synthesis::check_windows_runtime().map_err(|_| missing())?;
        let [encoder, decoder, joiner] = models(dir).ok_or_else(missing)?;
        let utf8 = |p: &Path| p.to_str().map(str::to_owned).ok_or_else(missing);
        let text = keywords::keywords(dir, phrases)?;
        let mut kw = KeywordSpotterConfig::default();
        kw.model_config.transducer.encoder = Some(utf8(&encoder)?);
        kw.model_config.transducer.decoder = Some(utf8(&decoder)?);
        kw.model_config.transducer.joiner = Some(utf8(&joiner)?);
        kw.model_config.tokens = Some(utf8(&dir.join("tokens.txt"))?);
        kw.model_config.provider = Some("cpu".into());
        kw.model_config.num_threads = 1;
        kw.max_active_paths = 8;
        kw.num_trailing_blanks = 1;
        kw.keywords_score = 1.;
        kw.keywords_threshold = 0.25;
        // Exact UTF-8 bytes for this profile. Sherpa takes an in-memory buffer in place of its global keyword file.
        kw.keywords_buf = Some(format!("{text}\n"));
        let spotter = KeywordSpotter::create(&kw).ok_or_else(missing)?;
        let stream = spotter.create_stream();
        let mut cfg = VadModelConfig::default();
        cfg.silero_vad.model = Some(utf8(&dir.join("silero_vad.onnx"))?);
        cfg.silero_vad.threshold = 0.5;
        cfg.silero_vad.min_silence_duration = 0.25;
        cfg.silero_vad.min_speech_duration = 0.15;
        cfg.silero_vad.window_size = 512;
        cfg.silero_vad.max_speech_duration = 20.;
        cfg.sample_rate = SAMPLE_RATE;
        cfg.num_threads = 1;
        cfg.provider = Some("cpu".into());
        let vad = VoiceActivityDetector::create(&cfg, 30.).ok_or_else(missing)?;
        Ok(Self {
            spotter,
            stream,
            vad,
            capture: Capture::default(),
            muted: false,
        })
    }
    pub fn recording(&self) -> Option<usize> {
        self.capture.active.as_ref().map(|note|note.who)
    }

    pub fn reset(&mut self) {
        self.spotter.reset(&self.stream);
        self.vad.reset();
        self.capture = Default::default();
        self.muted = false;
    }
    pub fn hear(&mut self, chunk: &[f32], coach: bool) -> Option<(usize, Vec<f32>)> {
        self.vad.accept_waveform(chunk);
        let speech = self.vad.detected();
        while !self.vad.is_empty() {
            self.vad.pop();
        }
        let mut keyword = None;
        if !coach && self.capture.active.is_none() {
            if self.muted {
                self.spotter.reset(&self.stream);
                self.muted = false;
            }
            self.stream.accept_waveform(SAMPLE_RATE, chunk);
            while self.spotter.is_ready(&self.stream) {
                self.spotter.decode(&self.stream);
                if let Some(result) = self
                    .spotter
                    .get_result(&self.stream)
                    .filter(|r| !r.keyword.is_empty())
                {
                    self.spotter.reset(&self.stream);
                    keyword = Some(result.keyword);
                    break;
                }
            }
        } else if coach {
            self.muted = true;
        }
        self.capture.hear(chunk, speech, keyword.as_deref(), coach)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn preroll_keeps_two_seconds_and_end_rules_require_the_right_coach() {
        let mut c = Capture::default();
        let a = [0.1; 800];
        for _ in 0..80 {
            c.hear(&a, false, None, false);
        }
        c.hear(&[0.4; 800], true, Some("Carlo-start"), false);
        for _ in 0..10 {
            c.hear(&a, true, None, false);
        }
        let mut hit = None;
        for _ in 0..18 {
            if let Some(row) = c.hear(&a, false, None, false) {
                hit = Some(row);
            }
        }
        let (who, samples) = hit.unwrap();
        assert_eq!(who, 1);
        assert_eq!(&samples[..2 * RATE], vec![0.1; 2 * RATE]);
        assert_eq!(samples[2 * RATE], 0.4);
        for _ in 0..40 {
            c.hear(&a, true, None, false);
        }
        c.hear(&a, true, Some("Jack-start"), false);
        assert!(c.active.is_none());
        c.hear(&a, true, Some("Fred"), true);
        assert!(c.active.is_none());
        c.hear(&a, false, Some("Fred"), false);
        for _ in 0..60 {
            assert!(c.hear(&a, false, None, false).is_none());
        }
        assert_eq!(c.hear(&a, false, None, false).unwrap().0, 2);
    }
}
