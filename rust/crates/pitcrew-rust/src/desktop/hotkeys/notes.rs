use pitcrew_services::{audio::device::Device, phrases::L};
use serde_json::{json, Value};
use std::{
    io,
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};
const RATE: u32 = 16_000;

pub(super) fn context(
    s: &super::Snapshot,
    speech: Option<&pitcrew_services::audio::Speech>,
) -> Value {
    let f = s.live.frame.as_ref();
    let track = f.map(|f| {
        format!("{} {}", f.track, s.gauges.track_variation)
            .trim()
            .to_owned()
    });
    let lines = speech.zip(s.speech_since)
        .map(|(speech, since)| speech.recent_lines(since))
        .unwrap_or_default()
        .into_iter()
        .map(|line| json!({"At":line.at,"Coach":line.coach,"Text":line.text,"SecondsBefore":line.seconds_before}))
        .collect::<Vec<_>>();
    json!({"At":pitcrew_core::championship::dotnet::utc_now_iso(),"Game":s.live.game,
        "Track":track,"Car":f.map(|f|&f.car),"Session":format!("{:?}",s.gauges.session),
        "Lap":f.map(|f|f.lap),"LapDistance":s.gauges.lap_distance,"SessionId":s.session_id,
        "Position":s.gauges.position,"Language":L::lang(),"RecentLines":lines,"WokenBy":null})
}
pub(super) struct Note {
    device: Device,
    pcm: Arc<Mutex<Vec<i16>>>,
    pub began: Instant,
    meta: Value,
    folder: PathBuf,
}
impl Note {
    pub fn start(folder: &Path, meta: Value) -> Result<Self, &'static str> {
        let pcm = Arc::new(Mutex::new(Vec::new()));
        let buf = pcm.clone();
        let device = Device::capture_i16(RATE, move |chunk| {
            if let Ok(mut pcm) = buf.try_lock() {
                let n = chunk.len().min(RATE as usize * 120 - pcm.len());
                pcm.extend_from_slice(&chunk[..n]);
            }
        })
        .map_err(|_| "ui.voicelab.no_mic")?;
        beep(true);
        Ok(Self {
            device,
            pcm,
            began: Instant::now(),
            meta,
            folder: folder.join("VoiceNotes"),
        })
    }
    pub fn finish(self) -> io::Result<Option<(PathBuf, usize)>> {
        drop(self.device);
        let pcm = self
            .pcm
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        save(&self.folder, &self.meta, &pcm)
    }
}

pub(in crate::desktop) fn wake_note(
    profile: &Path,
    meta: &Value,
    samples: &[f32],
    heard: &str,
) -> io::Result<Option<PathBuf>> {
    // Detector keeps at most two seconds before the keyword and eight of speech.
    if samples.len() > RATE as usize * 10 || !meta["WokenBy"].is_string() {
        return Ok(None);
    }
    let pcm = samples
        .iter()
        .map(|&v| (v.clamp(-1., 1.) * i16::MAX as f32).round() as i16)
        .collect::<Vec<_>>();
    let Some((path, _)) = save(&profile.join("VoiceNotes"), meta, &pcm)? else {
        return Ok(None);
    };
    if !heard.trim().is_empty() {
        annotate(&path, "heard", heard)?;
    }
    Ok(Some(path))
}

fn save(folder: &Path, meta: &Value, pcm: &[i16]) -> io::Result<Option<(PathBuf, usize)>> {
    if pcm.len() < (RATE as usize * 6 / 10) {
        return Ok(None);
    }
    if !pcm.iter().any(|s| s.unsigned_abs() >= 50) {
        return Err(io::Error::other(L::get_args(
            "ui.voicenote.silent",
            &[L::get("x.microphone").into()],
        )));
    }
    let started = meta["At"]
        .as_str()
        .map(str::to_owned)
        .unwrap_or_else(pitcrew_core::championship::dotnet::utc_now_iso);
    let stamp = started
        .chars()
        .take(19)
        .map(|c| match c {
            'T' => '_',
            '0'..='9' => c,
            _ => '-',
        })
        .collect::<String>();
    std::fs::create_dir_all(folder)?;
    let tmp = tempfile::Builder::new()
        .prefix(&format!("{stamp}_"))
        .suffix(".wav")
        .tempfile_in(folder)?;
    let mut wav = hound::WavWriter::new(
        tmp.reopen()?,
        hound::WavSpec {
            channels: 1,
            sample_rate: RATE,
            bits_per_sample: 16,
            sample_format: hound::SampleFormat::Int,
        },
    )
    .map_err(io::Error::other)?;
    for &s in pcm {
        wav.write_sample(s).map_err(io::Error::other)?;
    }
    wav.finalize().map_err(io::Error::other)?;
    let file = tmp.path().to_owned();
    let sidecar = file.with_extension("json");
    let mut txt = tempfile::NamedTempFile::new_in(folder)?;
    let seconds = (pcm.len() as f64 * 10. / RATE as f64).round() / 10.;
    serde_json::to_writer_pretty(
        txt.as_file_mut(),
        &json!({"started":started,"seconds":seconds,"heard":null,"answered":null,"context":meta}),
    )?;
    txt.persist_noclobber(&sidecar)?;
    if let Err(e) = tmp.keep() {
        let _ = std::fs::remove_file(sidecar);
        return Err(e.error);
    }
    Ok(Some((file, pcm.len())))
}

/// Update the paired note only after recognition or a coach answer. The audio and
/// original context remain available if recognition fails or the app is closed.
pub(in crate::desktop) fn annotate(wav: &Path, field: &str, text: &str) -> io::Result<()> {
    let path = wav.with_extension("json");
    let info = path.symlink_metadata()?;
    if !info.is_file() || info.len() > 128 * 1024 || !matches!(field, "heard" | "answered") {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut meta: Value = serde_json::from_slice(&std::fs::read(&path)?)?;
    if !meta["context"].is_object() {
        return Err(io::ErrorKind::InvalidData.into());
    }
    meta[field] = Value::from(text);
    let mut tmp =
        tempfile::NamedTempFile::new_in(path.parent().ok_or(io::ErrorKind::InvalidInput)?)?;
    serde_json::to_writer_pretty(tmp.as_file_mut(), &meta)?;
    tmp.persist(path)?;
    Ok(())
}

fn cue(start: bool) -> Vec<f32> {
    let (hz, n, gap) = if start {
        (1046., 90, 0)
    } else {
        (659., 70, 50)
    };
    let tone = (0..n * 16)
        .map(|i| (std::f32::consts::TAU * hz * i as f32 / RATE as f32).sin() * 0.25)
        .collect::<Vec<_>>();
    if start {
        return tone;
    }
    let mut pair = tone.clone();
    pair.resize(tone.len() + gap * 16, 0.);
    pair.extend(tone);
    pair
}

pub(in crate::desktop) fn beep(start: bool) {
    std::thread::spawn(move || {
        let tone = cue(start);
        let mut position = 0;
        let (tx, rx) = std::sync::mpsc::sync_channel(1);
        let Ok(_device) = Device::playback_f32(RATE, move |out| {
            let n = out.len().min(tone.len() - position);
            out[..n].copy_from_slice(&tone[position..position + n]);
            out[n..].fill(0.);
            position += n;
            if n == 0 {
                let _ = tx.try_send(());
            }
        }) else {
            return;
        };
        let _ = rx.recv_timeout(Duration::from_secs(1));
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn a_saved_note_keeps_its_context_and_skips_a_short_or_silent_press() {
        let t = tempfile::tempdir().unwrap();
        let m = json!({"At":"2026-10-22T18:00:00.1234567Z","Car":"GT3","Lap":7});
        assert!(save(t.path(), &m, &[80; 100]).unwrap().is_none());
        assert!(save(t.path(), &m, &[49; 16000]).is_err());
        assert_eq!(std::fs::read_dir(t.path()).unwrap().count(), 0);
        let (p, n) = save(t.path(), &m, &[i16::MIN; 16000]).unwrap().unwrap();
        assert_eq!(n, 16000);
        assert!(p
            .file_name()
            .unwrap()
            .to_string_lossy()
            .starts_with("2026-10-22_18-00-00"));
        assert_eq!(hound::WavReader::open(&p).unwrap().duration(), 16000);
        annotate(&p, "heard", "Fuel?").unwrap();
        annotate(&p, "answered", "Two laps").unwrap();
        let meta: Value =
            serde_json::from_slice(&std::fs::read(p.with_extension("json")).unwrap()).unwrap();
        assert_eq!(meta["context"], m);
        assert_eq!(meta["seconds"], 1.0);
        assert_eq!(meta["heard"], "Fuel?");
        assert_eq!(meta["answered"], "Two laps");
    }

    #[test]
    fn note_context_ignores_hud_and_private_messages_even_with_coach_names() {
        let mut s = super::super::Snapshot::default();
        s.speech_since = Some(Instant::now());
        s.gauges.lap_distance = 57.5;
        Arc::make_mut(&mut s.messages).push_back(("Jack".into(), "unplayed".into()));
        Arc::make_mut(&mut s.messages).push_back(("Community".into(), "private".into()));
        let context = context(&s, None);
        assert_eq!(context["LapDistance"], 57.5);
        assert_eq!(context["RecentLines"], json!([]));
        assert!(!context.to_string().contains("private"));
        assert!(!context.to_string().contains("unplayed"));
    }
    #[test]
    fn one_high_start_tone_and_two_lower_confirmations() {
        assert_eq!(cue(true).len(), 90 * 16);
        let saved = cue(false);
        assert_eq!(saved.len(), 190 * 16);
        assert!(saved[70 * 16..120 * 16].iter().all(|n| *n == 0.));
        assert_eq!(saved[..70 * 16], saved[120 * 16..]);
    }
}
