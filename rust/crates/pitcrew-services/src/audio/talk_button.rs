//! An explicit, bounded button press for the local Whisper recognizer.
//! The offline model and its audio buffers are released at the end of every question.
use super::{device::Device, whisper_download as packs};
use sherpa_onnx::{OfflineRecognizer, OfflineRecognizerConfig};
use std::path::{Path, PathBuf};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc, Mutex,
};
use std::time::Duration;

const RATE: i32 = 16_000;
const LIMIT: usize = RATE as usize * 8;
const MISSING: &str = "ui.talkback.local_model";
const EMPTY: &str = "ui.voicelab.take_empty";
type Transcript = Result<String, &'static str>;

struct Model {
    encoder: PathBuf,
    decoder: PathBuf,
    tokens: PathBuf,
    language: String,
}

fn local_model(dir: &Path, language: &str) -> Option<Model> {
    let mut paths: Vec<_> = std::fs::read_dir(dir)
        .ok()?
        .filter_map(Result::ok)
        .map(|p| p.path())
        .filter(|p| p.is_file())
        .collect();
    paths.sort_by_key(|p| {
        (
            !p.file_name()
                .unwrap_or_default()
                .to_string_lossy()
                .contains("int8"),
            p.clone(),
        )
    });
    let file = |suffix: &str, part: &str| {
        paths
            .iter()
            .find(|p| {
                let name = p.file_name().unwrap_or_default().to_string_lossy();
                name.ends_with(suffix) && name.contains(part)
            })
            .cloned()
    };
    Some(Model {
        encoder: file(".onnx", "encoder")?,
        decoder: file(".onnx", "decoder")?,
        tokens: file("tokens.txt", "")?,
        language: language.into(),
    })
}

fn model(root: &Path, language: &str) -> Option<Model> {
    let language = language.split(['-', '_']).next()?.to_ascii_lowercase();
    if let Some(model) = local_model(&packs::versioned(root, &language), &language) {
        return Some(model);
    }
    let folder = if matches!(language.as_str(), "fr" | "ko" | "ja") {
        "whisper-small"
    } else {
        "whisper-base"
    };
    let mut roots = vec![root.join("Speech")];
    if let Some(base) = root.parent() {
        roots.push(base.join("PitCrew/Speech"));
    }
    for path in [
        std::env::current_exe()
            .ok()
            .and_then(|p| p.parent().map(Path::to_owned)),
        std::env::current_dir().ok(),
    ]
    .into_iter()
    .flatten()
    {
        roots.extend(path.ancestors().take(8).map(|p| p.join("Voices/Speech")));
    }
    roots
        .into_iter()
        .find_map(|r| local_model(&r.join(folder), &language))
}

pub(super) fn transcribe_wake(root:&Path, language:&str,samples:Vec<f32>)->Result<String,&'static str>{
    transcribe(&model(root,language).ok_or(MISSING)?,RATE,samples)
}

fn transcribe(model: &Model, rate: i32, mut samples: Vec<f32>) -> Transcript {
    if samples.len() < (rate / 8) as usize || !samples.iter().any(|s| s.abs() > 0.0001) {
        return Err(EMPTY);
    }
    #[cfg(windows)]
    super::synthesis::check_windows_runtime().map_err(|_| MISSING)?;
    let mut config = OfflineRecognizerConfig::default();
    let m = &mut config.model_config;
    m.whisper.encoder = Some(model.encoder.to_str().ok_or(MISSING)?.into());
    m.whisper.decoder = Some(model.decoder.to_str().ok_or(MISSING)?.into());
    m.whisper.language = Some(model.language.clone());
    m.whisper.task = Some("transcribe".into());
    m.tokens = Some(model.tokens.to_str().ok_or(MISSING)?.into());
    m.num_threads = 2;
    m.provider = Some("cpu".into());
    config.decoding_method = Some("greedy_search".into());
    let recognizer = OfflineRecognizer::create(&config).ok_or(MISSING)?;
    let stream = recognizer.create_stream();
    // Releasing PTT can cut the final word short. Allow Whisper one second of trailing silence.
    samples.resize(samples.len() + rate as usize, 0.);
    stream.accept_waveform(rate, &samples);
    recognizer.decode(&stream);
    stream
        .get_result()
        .map(|r| r.text.trim().to_owned())
        .filter(|s| !s.is_empty())
        .ok_or(EMPTY)
}

#[derive(Default)]
pub struct TalkButton {
    stop: Option<mpsc::Sender<bool>>,
    result: Option<mpsc::Receiver<Transcript>>,
    recording: Arc<AtomicBool>,
    cancelled: bool,
    download: Option<packs::Download>,
}

impl TalkButton {
    pub fn decode_pcm(root:&Path,language:&str,pcm:Vec<f32>)->Result<String,&'static str>{
        if pcm.len()>LIMIT{return Err(EMPTY);}
        let model=model(root,language).ok_or(MISSING)?;
        transcribe(&model,RATE,pcm)
    }

    pub fn installed(root: &Path, lang: &str) -> bool {
        model(root, lang).is_some()
    }
    pub fn model_size_mb(lang: &str) -> i32 {
        packs::size_mb(lang)
    }
    pub fn download(&mut self, root: &Path, lang: &str) {
        if !self.busy() {
            self.cancelled = false;
            self.download = Some(packs::Download::start(root, lang));
        }
    }
    pub fn download_progress(&self) -> Option<u8> {
        self.download
            .as_ref()
            .map(|d| d.progress.load(Ordering::Acquire))
    }

    pub fn press(&mut self, data_root: &Path, language: &str) -> Result<(), &'static str> {
        if self.busy() {
            return Ok(());
        }
        let model = model(data_root, language).ok_or(MISSING)?;
        #[cfg(windows)]
        super::synthesis::check_windows_runtime().map_err(|_| MISSING)?;
        let samples = Arc::new(Mutex::new(Vec::with_capacity(LIMIT)));
        let sink = samples.clone();
        let device = Device::capture_f32(RATE as u32, move |input| {
            if let Ok(mut buf) = sink.try_lock() {
                let n = input.len().min(LIMIT - buf.len());
                buf.extend_from_slice(&input[..n]);
            }
        })
        .map_err(|_| "ui.voicelab.no_mic")?;
        let (stop, ending) = mpsc::channel();
        let (finish, result) = mpsc::channel();
        let running = self.recording.clone();
        self.cancelled = false;
        running.store(true, Ordering::Release);
        std::thread::spawn(move || {
            let decode = match ending.recv_timeout(Duration::from_secs(8)) {
                Ok(released) => released,
                Err(mpsc::RecvTimeoutError::Timeout) => true,
                Err(mpsc::RecvTimeoutError::Disconnected) => false,
            };
            drop(device);
            running.store(false, Ordering::Release);
            if decode {
                let pcm = std::mem::take(&mut *samples.lock().unwrap());
                let _ = finish.send(transcribe(&model, RATE, pcm));
            }
        });
        self.stop = Some(stop);
        self.result = Some(result);
        Ok(())
    }

    pub fn is_recording(&self) -> bool {
        self.recording.load(Ordering::Acquire)
    }
    pub fn busy(&self) -> bool {
        self.result.is_some() || self.download.is_some()
    }
    pub fn release(&mut self) {
        if let Some(tx) = self.stop.take() {
            let _ = tx.send(true);
        }
    }
    pub fn cancel(&mut self) {
        self.cancelled = true;
        if let Some(d) = &self.download {
            d.cancel.store(true, Ordering::Release);
        }
        if let Some(tx) = self.stop.take() {
            let _ = tx.send(false);
        }
    }
    pub fn poll(&mut self) -> Option<Transcript> {
        if let Some(d) = &self.download {
            let ok = d.poll()?;
            self.download = None;
            return (!ok && !self.cancelled).then_some(Err("ui.talkback.local_install_failed"));
        }
        let reply = match self.result.as_ref()?.try_recv() {
            Ok(reply) => reply,
            Err(mpsc::TryRecvError::Disconnected) => Err(EMPTY),
            Err(mpsc::TryRecvError::Empty) => return None,
        };
        self.stop = None;
        self.result = None;
        (!self.cancelled).then_some(reply)
    }
}

impl Drop for TalkButton {
    fn drop(&mut self) {
        self.cancel();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn speech_model_selects_complete_int8_assets_and_rejects_silence() {
        let dir = tempfile::tempdir().unwrap();
        for f in [
            "base-encoder.onnx",
            "base-encoder.int8.onnx",
            "base-decoder.onnx",
            "base-tokens.txt.part",
        ] {
            std::fs::write(dir.path().join(f), []).unwrap();
        }
        assert!(local_model(dir.path(), "nl").is_none());
        std::fs::write(dir.path().join("base-tokens.txt"), []).unwrap();
        let model = local_model(dir.path(), "nl").unwrap();
        assert!(model.encoder.ends_with("base-encoder.int8.onnx"));
        assert_eq!(transcribe(&model, RATE, vec![0.; 16_000]), Err(EMPTY));
    }
    #[test]
    #[ignore = "requires local Whisper and PitCrew Voices"]
    fn hears_a_synthetic_fuel_question_without_a_microphone() {
        use crate::phrases::CoachSpeech;
        use pitcrew_core::coaching::{TalkBack, TalkBackAsk};
        let root = std::env::var_os("PITCREW_TEST_VOICES")
            .map(PathBuf::from)
            .or_else(super::super::find_voices)
            .unwrap();
        let model = local_model(&root.join("Speech/whisper-base"), "en").unwrap();
        let speech = super::super::Speech::open(&root, "en").unwrap();
        let wav = speech
            .render_wav("Carlo, how much fuel do I have left?", "Carlo")
            .unwrap();
        let mut reader = hound::WavReader::new(std::io::Cursor::new(wav)).unwrap();
        let rate = reader.spec().sample_rate as i32;
        let pcm = reader
            .samples::<i16>()
            .collect::<Result<Vec<_>, _>>()
            .unwrap()
            .into_iter()
            .map(|s| s as f32 / 32768.)
            .collect();
        let heard = transcribe(&model, rate, pcm).unwrap();
        let request = TalkBack::understand(&heard, "en").expect(&heard);
        assert_eq!(request.ask, TalkBackAsk::Fuel, "{heard}");
    }
}
