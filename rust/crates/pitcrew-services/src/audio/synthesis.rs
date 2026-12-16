//! Local Supertonic 3 and converted Piper voices, using the same sherpa-onnx
//! runtime, voice files, speaker ids, signal conditioning and speed as SpeechEngine.cs.

use crate::phrases::speech_text::{for_speech, for_supertonic};
use hound::{SampleFormat, WavSpec, WavWriter};
use sherpa_onnx::{
    GenerationConfig, OfflineTts, OfflineTtsConfig, OfflineTtsSupertonicModelConfig,
};
use std::collections::{HashMap, VecDeque};
use std::io::{Cursor, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc,
};

const FILES: [&str; 7] = [
    "duration_predictor.int8.onnx",
    "text_encoder.int8.onnx",
    "vector_estimator.int8.onnx",
    "vocoder.int8.onnx",
    "tts.json",
    "unicode_indexer.bin",
    "voice.bin",
];

pub(super) fn available(root: &Path) -> bool {
    FILES
        .iter()
        .all(|f| root.join("supertonic-3").join(f).is_file())
}

pub fn find_voices() -> Option<PathBuf> {
    let binary = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(Path::to_owned));
    [binary, std::env::current_dir().ok()]
        .into_iter()
        .flatten()
        .flat_map(|base| {
            base.ancestors()
                .take(8)
                .map(|p| p.join("Voices"))
                .collect::<Vec<_>>()
        })
        .find(|path| available(path))
}

/// Read converted models from earlier installations without writing to them.
pub fn user_voices() -> Option<PathBuf> {
    if cfg!(windows) {
        std::env::var_os("LOCALAPPDATA").map(PathBuf::from)
    } else {
        std::env::var_os("XDG_DATA_HOME")
            .map(PathBuf::from)
            .filter(|p| p.is_absolute())
            .or_else(|| std::env::var_os("HOME").map(|p| PathBuf::from(p).join(".local/share")))
    }
    .map(|p| p.join("PitCrew").join("Voices"))
}

pub const SUPERTONIC_NAMES: [&str; 10] = ["F1", "F2", "F3", "F4", "F5", "M1", "M2", "M3", "M4", "M5"];

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum LocalVoice {
    Supertonic(usize),
    Piper(PathBuf),
}

pub(super) fn coach(voice: &str) -> (usize, &'static str, i32, f32) {
    match voice {
        "Carlo" => (1, "M5", 9, 1.1),
        "Fred" => (2, "M4", 8, 1.2),
        _ => (0, "M1", 5, 1.0),
    }
}

fn piper_default(index: usize, language: &str) -> Option<&'static str> {
    Some(
        match language {
            "en" => [
                "en_GB-cori-high",
                "en_US-lessac-high",
                "en_US-libritts-high",
            ],
            "nl" => [
                "nl_NL-pim-medium",
                "nl_NL-ronnie-medium",
                "nl_BE-rdh-medium",
            ],
            "de" => [
                "de_DE-thorsten-high",
                "de_DE-karlsson-low",
                "de_DE-thorsten_emotional-medium",
            ],
            "fr" => ["fr_FR-tom-medium", "fr_FR-gilles-low", "fr_FR-upmc-medium"],
            "es" => [
                "es_ES-davefx-medium",
                "es_ES-sharvard-medium",
                "es_MX-ald-medium",
            ],
            "pl" => [
                "pl_PL-darkman-medium",
                "pl_PL-bass-high",
                "pl_PL-mc_speech-medium",
            ],
            _ => return None,
        }[index],
    )
}

pub fn converted(file: &Path) -> bool {
    if !file.with_extension("tokens.txt").is_file() {
        return false;
    }
    let Ok(mut input) = std::fs::File::open(file) else {
        return false;
    };
    let Ok(meta) = input.metadata() else {
        return false;
    };
    let n = meta.len().min(2048) as usize;
    let mut tail = [0; 2048];
    input.seek(SeekFrom::End(-(n as i64))).is_ok()
        && input.read_exact(&mut tail[..n]).is_ok()
        && tail[..n].windows(12).any(|w| w == b"converted_by")
}

pub(super) struct Models {
    root: PathBuf,
    piper: [Option<PathBuf>; 3],
    speakers: [usize; 3],
    supertonic: Option<OfflineTts>,
    cache: VecDeque<(PathBuf, OfflineTts)>,
}

impl Models {
    pub(super) fn new(root: &Path, language: &str) -> Self {
        let user = user_voices();
        let espeak = root.join("espeak-ng-data/phontab").is_file();
        let piper = std::array::from_fn(|i| {
            let name = format!("{}.onnx", piper_default(i, language.split('-').next()?)?);
            if !espeak {
                return None;
            }
            user.iter()
                .map(|p| p.join(&name))
                .chain(std::iter::once(root.join(&name)))
                .find(|p| converted(p))
        });
        Self {
            root: root.into(),
            piper,
            speakers: ["Jack", "Carlo", "Fred"].map(|v| coach(v).2 as usize),
            supertonic: None,
            cache: VecDeque::new(),
        }
    }

    pub(super) fn select(&mut self, choices: &[Option<LocalVoice>; 3]) {
        let espeak = self.root.join("espeak-ng-data/phontab").is_file();
        for (i, choice) in choices.iter().enumerate() {
            match choice {
                Some(LocalVoice::Supertonic(id)) if *id < SUPERTONIC_NAMES.len() => {
                    self.speakers[i] = *id;
                    self.piper[i] = None;
                }
                Some(LocalVoice::Piper(file)) if espeak && converted(file) => {
                    self.piper[i] = Some(file.clone());
                }
                _ => {}
            }
        }
    }

    pub(super) fn key(&self, voice: &str, language: &str) -> String {
        let (i, _, _, speed) = coach(voice);
        let label = SUPERTONIC_NAMES[self.speakers[i]];
        match &self.piper[i] {
            Some(p) => format!(
                "{}@{speed:.2}",
                p.file_name().unwrap_or_default().to_string_lossy()
            ),
            None => format!("supertonic:{label}@{speed:.2}@{language}"),
        }
    }

    pub(super) fn has_piper(&self, voice: &str) -> bool {
        self.piper[coach(voice).0].is_some()
    }

    fn model(&mut self, voice: &str) -> Result<&OfflineTts, String> {
        let mut cfg = OfflineTtsConfig::default();
        cfg.model.num_threads = 1;
        cfg.model.provider = Some("cpu".into());
        cfg.max_num_sentences = 1;
        cfg.silence_scale = 0.2;
        if let Some(p) = self.piper[coach(voice).0].as_ref() {
            if let Some(i) = self.cache.iter().position(|(path, _)| path == p) {
                let entry = self.cache.remove(i).unwrap();
                self.cache.push_front(entry);
            } else {
                cfg.model.vits.model = Some(p.to_string_lossy().into());
                cfg.model.vits.tokens =
                    Some(p.with_extension("tokens.txt").to_string_lossy().into());
                cfg.model.vits.data_dir =
                    Some(self.root.join("espeak-ng-data").to_string_lossy().into());
                let model = OfflineTts::create(&cfg)
                    .ok_or_else(|| format!("Cannot load {}", p.display()))?;
                self.cache.push_front((p.clone(), model));
                self.cache.truncate(3);
            }
            return Ok(&self.cache.front().unwrap().1);
        }
        let model = &mut self.supertonic;
        if model.is_none() {
            let [duration_predictor, text_encoder, vector_estimator, vocoder, tts_json, unicode_indexer, voice_style] =
                FILES.map(|f| {
                    Some(
                        self.root
                            .join("supertonic-3")
                            .join(f)
                            .to_string_lossy()
                            .into(),
                    )
                });
            cfg.model.supertonic = OfflineTtsSupertonicModelConfig {
                duration_predictor,
                text_encoder,
                vector_estimator,
                vocoder,
                tts_json,
                unicode_indexer,
                voice_style,
            };
            *model = OfflineTts::create(&cfg);
        }
        model
            .as_ref()
            .ok_or_else(|| "Cannot load Supertonic 3".into())
    }

    pub(super) fn render(
        &mut self,
        text: &str,
        voice: &str,
        language: &str,
        speed: f32,
        cancelled: Option<Arc<AtomicBool>>,
    ) -> Result<Vec<u8>, String> {
        if text.trim().is_empty() || text.contains('\0') {
            return Err("Invalid speech text".into());
        }
        let sid = self.speakers[coach(voice).0] as i32;
        let mut config = GenerationConfig {
            speed,
            ..Default::default()
        };
        let mut words = for_speech(text, language);
        if !self.has_piper(voice) {
            let lang = language.split('-').next().unwrap_or("en").to_lowercase();
            config.sid = sid;
            config.num_steps = 4;
            config.extra = Some(HashMap::from([
                ("lang".into(), lang.as_str().into()),
                ("seed".into(), 1234.into()),
            ]));
            words = for_supertonic(&words, &lang);
        }
        let model = self.model(voice)?;
        let keep_speaking =
            cancelled.map(|flag| move |_: &[f32], _: f32| !flag.load(Ordering::Acquire));
        let audio = model
            .generate_with_config(&words, &config, keep_speaking)
            .ok_or_else(|| "Speech synthesis failed".to_owned())?;
        let rate = audio.sample_rate();
        if rate <= 0 || audio.samples().is_empty() {
            return Err("Empty speech".into());
        }
        wave(audio.samples(), rate as u32)
    }
}

fn wave(samples: &[f32], rate: u32) -> Result<Vec<u8>, String> {
    let peak = samples.iter().map(|v| v.abs()).fold(0.0, f32::max);
    let first = samples
        .iter()
        .position(|v| v.abs() > peak * 0.02)
        .unwrap_or(0)
        .saturating_sub((rate * 30 / 1000) as usize);
    let end = samples
        .iter()
        .rposition(|v| v.abs() > peak * 0.02)
        .map_or(samples.len(), |i| {
            (i + 1 + (rate * 80 / 1000) as usize).min(samples.len())
        });
    let samples = &samples[first..end];
    let frame = (rate / 50).max(1) as usize;
    let energies: Vec<f64> = samples
        .chunks_exact(frame)
        .map(|w| w.iter().map(|v| f64::from(*v).powi(2)).sum::<f64>() / frame as f64)
        .collect();
    let loudest = energies.iter().copied().fold(0.0, f64::max);
    let gain = if loudest > 1e-10 {
        let speech: Vec<_> = energies
            .iter()
            .copied()
            .filter(|e| *e >= loudest / 100.0)
            .collect();
        (10f64.powf(-21.0 / 20.0) / (speech.iter().sum::<f64>() / speech.len() as f64).sqrt())
            .clamp(0.25, 4.0) as f32
    } else {
        1.0
    };
    let spec = WavSpec {
        channels: 1,
        sample_rate: rate,
        bits_per_sample: 16,
        sample_format: SampleFormat::Int,
    };
    let mut buffer = Cursor::new(Vec::new());
    let mut writer = WavWriter::new(&mut buffer, spec).map_err(|e| e.to_string())?;
    for &s in samples {
        let x = s * gain;
        let y = if x.abs() <= 0.7 {
            x
        } else {
            x.signum() * (0.7 + 0.29 * ((x.abs() - 0.7) / 0.29).tanh())
        };
        writer
            .write_sample((y * 32767.0).round() as i16)
            .map_err(|e| e.to_string())?;
    }
    writer.finalize().map_err(|e| e.to_string())?;
    Ok(buffer.into_inner())
}

#[cfg(test)]
mod real_voice_tests {
    use super::*;

    #[test]
    fn selecting_a_speaker_overrides_installed_piper_and_separates_cache_keys() {
        let mut models = Models::new(Path::new("."), "ja");
        models.piper[0] = Some("old.onnx".into());
        models.select(&[Some(LocalVoice::Supertonic(0)), None, Some(LocalVoice::Supertonic(99))]);
        assert!(!models.has_piper("Jack"));
        assert_eq!(models.key("Jack", "ja"), "supertonic:F1@1.00@ja");
        assert_eq!(models.key("Carlo", "ja"), "supertonic:M5@1.10@ja");
        assert_eq!(models.key("Fred", "ja"), "supertonic:M4@1.20@ja");
    }

    #[test]
    #[ignore = "requires installed Supertonic voices"]
    fn selectable_speakers_render_distinct_audio() {
        let root = find_voices().unwrap();
        #[cfg(windows)]
        check_windows_runtime().unwrap();
        let mut models = Models::new(&root, "nl");
        let mut samples = std::collections::HashSet::new();
        for id in 0..SUPERTONIC_NAMES.len() {
            models.select(&[Some(LocalVoice::Supertonic(id)), None, None]);
            let wav = models.render("Goede ronde.", "Jack", "nl", 1.0, None).unwrap();
            assert!(wav.len() > 10000);
            assert!(samples.insert(wav));
        }
    }

    /// Renders the three coaches with the voices installed on this computer, without playing anything.
    /// Opt-in: `cargo test -p pitcrew-services real_voices -- --ignored --nocapture`.
    #[test]
    #[ignore = "needs the installed voices and the bundled speech runtime"]
    fn real_voices_render_every_coach() {
        let root = find_voices().expect("a Voices folder above the test binary");
        #[cfg(windows)]
        check_windows_runtime().unwrap();
        let mut models = Models::new(&root, "en");
        for round in 0..3 {
            for coach in ["Jack", "Carlo", "Fred"] {
                eprintln!("round {round} {coach}: {}", models.key(coach, "en"));
                let wav = models
                    .render(
                        "Welcome to the Nordschleife. Take the first lap easy.",
                        coach,
                        "en",
                        1.0,
                        Some(Arc::new(AtomicBool::new(false))),
                    )
                    .unwrap();
                assert!(wav.len() > 1000);
            }
        }
    }
}

/// Windows also ships an onnxruntime.dll. A build launched outside its own bundle
/// can bind to that older DLL. Check the stable C entry point before sherpa-onnx
/// tries to use API 28. Its native initializer assumes this version is available.
#[cfg(windows)]
pub(super) fn check_windows_runtime() -> Result<(), String> {
    use std::ffi::{c_char, c_void};
    use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};
    #[repr(C)]
    struct OrtApiBase {
        get_api: unsafe extern "system" fn(u32) -> *const c_void,
        version_string: unsafe extern "system" fn() -> *const c_char,
    }
    let dll: Vec<u16> = "onnxruntime.dll".encode_utf16().chain(Some(0)).collect();
    // Query the runtime already imported by the application, using ONNX Runtime's
    // stable OrtApiBase struct (the same two function pointers since API 1).
    unsafe {
        let module = GetModuleHandleW(dll.as_ptr());
        let symbol = if module.is_null() {
            None
        } else {
            GetProcAddress(module, c"OrtGetApiBase".as_ptr().cast())
        };
        let entry: unsafe extern "system" fn() -> *const OrtApiBase = std::mem::transmute(
            symbol.ok_or("The loaded ONNX runtime does not export OrtGetApiBase")?,
        );
        let base = entry().as_ref().ok_or("The ONNX runtime is unavailable")?;
        if (base.get_api)(28).is_null() {
            return Err("The loaded onnxruntime.dll is too old for speech. Keep the bundled DLLs beside the executable.".into());
        }
    }
    Ok(())
}
