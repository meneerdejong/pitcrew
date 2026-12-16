//! Local coach voices. Speech is rendered off the telemetry thread, queued by coach
//! priority, and played on the computer's default output.

mod whisper_download;
mod talk_button;
pub use talk_button::TalkButton;
mod cues;
pub mod device;
pub mod routing;
pub mod cloud_audio;
pub mod wake;
pub use cues::CueOutput;
mod pitch;
mod playback;
mod history;
pub use history::SpokenLine;
mod synthesis;

pub use synthesis::{converted as converted_piper, find_voices, user_voices, LocalVoice, SUPERTONIC_NAMES};

use crate::commentary::CommentaryDelivery;
use crate::engine::stand_ins::TtsService;
use crate::phrases::CoachSpeech;
use playback::{Playback, SystemPlayback};
use std::collections::VecDeque;
use std::path::{Path, PathBuf};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc, Condvar, Mutex,
};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};
use synthesis::Models;

static AUDIO_START: std::sync::LazyLock<Instant>=std::sync::LazyLock::new(Instant::now);
static AUDIBLE_UNTIL: std::sync::atomic::AtomicU64=std::sync::atomic::AtomicU64::new(0);
fn mark_game_duck_audio(samples:&[f32]){
    if samples.iter().any(|s|s.abs()>0.0005){AUDIBLE_UNTIL.store(AUDIO_START.elapsed().as_millis()as u64+160,Ordering::Release);}
}
/// Coach speech and cue signal after playback gain, with a small release across syllables.
pub fn game_duck_audible()->bool{AUDIBLE_UNTIL.load(Ordering::Acquire)>AUDIO_START.elapsed().as_millis()as u64}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Priority {
    Ordinary,
    Reply,
    Urgent,
    Spotter,
}

#[derive(Clone)]
enum Content {
    Text(String),
    Preview(String, String),
    Recording(PathBuf, String),
    Audio(Arc<Vec<u8>>),
}

#[derive(Clone)]
struct Line {
    voice: String,
    content: Content,
    priority: Priority,
    queued: Instant,
    max_wait: Duration,
    speed: f32,
}

impl Line {
    fn rank(&self) -> u8 {
        match self.voice.as_str() {
            "Jack" => 3,
            "Fred" => 1,
            _ => 2,
        }
    }
}

struct Current {
    line: Line,
    cancelled: Arc<AtomicBool>,
    resume: bool,
}

#[derive(Default)]
struct Queue {
    lines: VecDeque<Line>,
    current: Option<Current>,
    ended: Option<Instant>,
    held: bool,
    hold_until: Option<Instant>,
    spotter_hold: Option<Instant>,
    muted: bool,
    closing: bool,
    last_error: Option<String>,
}

impl Queue {
    fn cancel(&mut self, resume: bool) {
        if let Some(current) = &mut self.current {
            // Stop and mute are final even if another interrupt arrives before
            // the worker has returned from synthesis or the sound device.
            let already_cancelled = current.cancelled.swap(true, Ordering::AcqRel);
            current.resume = resume && (!already_cancelled || current.resume);
        }
    }

    fn insert(&mut self, line: Line, resumed: bool) {
        if self.muted {
            return;
        }
        let rank = line.rank();
        let priority = line.priority;
        let pos = self
            .lines
            .iter()
            .position(|waiting| {
                waiting.priority < priority
                    || (waiting.priority == priority
                        && (priority == Priority::Reply
                            || (priority == Priority::Ordinary
                                && (waiting.rank() < rank || (resumed && waiting.rank() == rank)))))
            })
            .unwrap_or(self.lines.len());
        self.lines.insert(pos, line);
        let limit = match priority {
            Priority::Ordinary => 3,
            Priority::Reply | Priority::Urgent => 4,
            Priority::Spotter => 5,
        };
        while self.lines.len() > limit {
            let victim = self
                .lines
                .iter()
                .enumerate()
                .min_by_key(|(_, line)| (line.priority, line.rank(), line.queued))
                .unwrap()
                .0;
            self.lines.remove(victim);
        }
    }

    fn next(&mut self, now: Instant) -> Option<Line> {
        loop {
            let first = self.lines.front()?;
            if self.hold_until.is_some_and(|t| t > now)
                || (self.spotter_hold.is_some() && first.priority != Priority::Spotter)
                || (self.held && first.priority < Priority::Urgent)
            {
                return None;
            }
            let line = self.lines.pop_front()?;
            if now.saturating_duration_since(line.queued) <= line.max_wait {
                return Some(line);
            }
        }
    }
}

type SharedQueue = Arc<(Mutex<Queue>, Condvar)>;

struct Voice {
    root: PathBuf,
    language: String,
    keys: [String; 3],
    models: Mutex<Models>,
}

impl Voice {
    fn new(root: &Path, language: &str) -> Self {
        let models = Models::new(root, language);
        let keys = ["Jack", "Carlo", "Fred"].map(|v| models.key(v, language));
        Self {
            root: root.into(),
            language: language.into(),
            keys,
            models: Mutex::new(models),
        }
    }

    fn key(&self, coach: &str) -> &str {
        &self.keys[synthesis::coach(coach).0]
    }

    fn render(
        &self,
        text: &str,
        coach: &str,
        speed: f32,
        cancelled: Option<Arc<AtomicBool>>,
    ) -> Result<Vec<u8>, String> {
        self.models
            .lock()
            .unwrap()
            .render(text, coach, &self.language, speed, cancelled)
    }
}

pub trait ExternalVoice:Send+Sync{
    fn cancel(&self){}
    fn key(&self,coach:&str)->Option<String>;
    fn render(&self,text:&str,coach:&str,speed:f32,cancel:&AtomicBool)->Result<Vec<u8>,String>;
}
type External=Arc<Mutex<Option<Arc<dyn ExternalVoice>>>>;
fn render_line(external:&External,text:&str,coach:&str,speed:f32,cancel:&AtomicBool,local:impl FnOnce()->Result<Vec<u8>,String>)->Result<Vec<u8>,String>{
    let provider=external.lock().unwrap().clone();
    if let Some(p)=provider.filter(|v|v.key(coach).is_some()){
        if let Ok(audio)=p.render(text,coach,speed,cancel){return Ok(audio);}
    }
    if cancel.load(Ordering::Acquire){return Err("cancelled".into())}
    local()
}
pub struct Speech {
    // The cue device reads these on its audio callback without locking the
    // speech queue or the cloud provider.
    muted: AtomicBool,
    voice_available: AtomicBool,
    external:External,
    local:bool,
    voice: Arc<Mutex<Arc<Voice>>>,
    queue: SharedQueue,
    history: Arc<Mutex<history::History>>,
    worker: Option<JoinHandle<()>>,
}

impl Speech {
    pub fn open(root: &Path, language: &str) -> Result<Arc<Self>, String> {
        if !synthesis::available(root) {
            return Err(format!(
                "Supertonic 3 voices are missing in {}",
                root.display()
            ));
        }
        #[cfg(windows)]
        synthesis::check_windows_runtime()?;
        Self::with_output(root, language, true, Box::new(SystemPlayback))
    }

    pub fn without_local(language:&str)->Result<Arc<Self>,String>{Self::with_output(Path::new(""),language,false,Box::new(SystemPlayback))}
    pub fn set_external(&self, provider: Option<Arc<dyn ExternalVoice>>) {
        self.stop();
        let old = {
            let mut slot = self.external.lock().unwrap();
            self.voice_available.store(self.local || provider.is_some(), Ordering::Release);
            std::mem::replace(&mut *slot, provider)
        };
        if let Some(old) = old {
            old.cancel();
        }
    }
    #[cfg(test)]
    fn start(root:&Path,language:&str,playback:Box<dyn Playback>)->Result<Arc<Self>,String>{Self::with_output(root,language,true,playback)
    }

    fn with_output(
        root: &Path,
        language: &str,
        local:bool,
        playback: Box<dyn Playback>,
    ) -> Result<Arc<Self>, String> {
        let voice = Arc::new(Mutex::new(Arc::new(Voice::new(root, language))));
        let queue: SharedQueue = Arc::default();
        let state = queue.clone();
        let history: Arc<Mutex<history::History>> = Arc::default();
        let spoken = history.clone();
        let synth = voice.clone();
        let external:External=Default::default();let provider=external.clone();
        let worker = std::thread::Builder::new()
            .name("pitcrew-speech".into())
            .spawn(move || speak_loop(state, synth, playback, provider, local, spoken))
            .map_err(|e| e.to_string())?;
        Ok(Arc::new(Self {
            external,local,
            muted: AtomicBool::new(false),
            voice_available: AtomicBool::new(local),
            voice,
            queue,
            history,
            worker: Some(worker),
        }))
    }

    pub fn set_language(&self, language: &str) {
        let mut voice = self.voice.lock().unwrap();
        if voice.language != language {
            self.stop();
            *voice = Arc::new(Voice::new(&voice.root, language));
        }
    }

    /// Apply a local Voice Lab selection immediately. Clearing a slot restores the language default.
    pub fn set_voice_choices(&self, choices: &[Option<PathBuf>; 3]) {
        self.set_local_voices(&choices.clone().map(|p| p.map(LocalVoice::Piper)));
    }

    /// Identify the active local model even if an external provider is configured.
    /// The suffix in the cache key describes synthesis settings, not the voice tag.
    pub fn local_voice_tag(&self, coach: &str, language: &str) -> Option<String> {
        let voice = self.voice.lock().unwrap();
        if !self.local || voice.language != language {
            return None;
        }
        Some(voice.key(coach).split_once('@')?.0.to_owned())
    }

    pub fn set_local_voices(&self, choices: &[Option<LocalVoice>; 3]) {
        let mut current = self.voice.lock().unwrap();
        let mut next = Voice::new(&current.root, &current.language);
        let mut models = next.models.lock().unwrap();
        models.select(choices);
        next.keys = ["Jack", "Carlo", "Fred"].map(|v| models.key(v, &next.language));
        drop(models);
        if next.keys != current.keys {
            self.stop();
            *current = Arc::new(next);
        }
    }

    pub fn set_muted(&self, muted: bool) {
        let mut q = self.queue.0.lock().unwrap();
        q.muted = muted;
        self.muted.store(muted, Ordering::Release);
        if muted {
            q.lines.clear();
            q.cancel(false);
        }
        self.queue.1.notify_one();
    }

    /// Speak a draft in its own language without changing the race or the installed voice selection.
    pub fn preview(&self,text:&str,coach:&str,language:&str,recording:Option<&Path>) {
        if text.trim().is_empty(){return}
        let mut q=self.queue.0.lock().unwrap();
        if q.muted {return}
        let content=match recording.filter(|file|file.is_file()){
            Some(path)=>Content::Recording(path.into(),String::new()), None=>Content::Preview(text.into(),language.into())
        };
        q.insert(Line{voice:coach.into(),content,priority:Priority::Reply,queued:Instant::now(),max_wait:Duration::from_secs(10),speed:1.0},false);
        self.queue.1.notify_one();
    }

    /// Play a provider test through the same user-selected endpoint and gain as live coaching.
    pub fn preview_audio(&self,coach:&str,wav:Vec<u8>){
        let mut q=self.queue.0.lock().unwrap();if q.muted || wav.is_empty(){return}
        q.insert(Line{voice:coach.into(),content:Content::Audio(Arc::new(wav)),priority:Priority::Reply,queued:Instant::now(),max_wait:Duration::from_secs(30),speed:1.},false);
        self.queue.1.notify_one();
    }
    pub fn last_error(&self) -> Option<String> {
        self.queue.0.lock().unwrap().last_error.clone()
    }

    fn add(
        &self,
        text: &str,
        coach: &str,
        priority: Priority,
        max_wait: Option<f64>,
        trigger: &str,
        replace: bool,
    ) {
        if text.trim().is_empty() {
            return;
        }
        let default = match priority {
            Priority::Urgent => 5.0,
            Priority::Spotter => 1.5,
            Priority::Reply => 10.0,
            Priority::Ordinary if coach == "Fred" => 12.0,
            Priority::Ordinary => 25.0,
        };
        let line = Line {
            voice: coach.into(),
            content: Content::Text(text.into()),
            priority,
            queued: Instant::now(),
            max_wait: Duration::try_from_secs_f64(max_wait.unwrap_or(default))
                .unwrap_or(Duration::ZERO),
            speed: CommentaryDelivery::speed_multiplier_for(Some(coach), Some(trigger)),
        };
        let mut q = self.queue.0.lock().unwrap();
        if q.muted {
            return;
        }
        if priority == Priority::Spotter && replace {
            q.lines.retain(|l| l.priority != Priority::Spotter);
        }
        if let Some(current) = &q.current {
            let old = &current.line;
            let cut = match priority {
                Priority::Ordinary => old.priority < Priority::Urgent && line.rank() > old.rank(),
                Priority::Reply => false,
                Priority::Urgent => old.priority < Priority::Urgent && q.spotter_hold.is_none(),
                Priority::Spotter => old.priority != Priority::Spotter || replace,
            };
            let resume = old.priority != Priority::Spotter;
            if cut {
                q.cancel(resume);
            }
        }
        q.insert(line, false);
        self.queue.1.notify_one();
    }
}

impl Drop for Speech {
    fn drop(&mut self) {
        {
            let mut q = self.queue.0.lock().unwrap();
            q.closing = true;
            self.muted.store(true, Ordering::Release);
            q.cancel(false);
            q.lines.clear();
            self.queue.1.notify_all();
        }
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
    }
}

fn speak_loop(
    queue: SharedQueue,
    voice: Arc<Mutex<Arc<Voice>>>,
    playback: Box<dyn Playback>,
    external: External,
    local: bool,
    history: Arc<Mutex<history::History>>,
) {
    loop {
        let (line, cancelled) = {
            let mut q = queue.0.lock().unwrap();
            loop {
                if q.closing {
                    return;
                }
                if let Some(line) = q.next(Instant::now()) {
                    let cancelled = Arc::new(AtomicBool::new(false));
                    q.current = Some(Current {
                        line: line.clone(),
                        cancelled: cancelled.clone(),
                        resume: false,
                    });
                    break (line, cancelled);
                }
                // A pending timed hold expires without another signal. Idle queues sleep until new work.
                q = if let Some(wait) = q
                    .hold_until
                    .and_then(|t| t.checked_duration_since(Instant::now()))
                {
                    queue.1.wait_timeout(q, wait).unwrap().0
                } else {
                    queue.1.wait(q).unwrap()
                };
            }
        };
        let (pace,pitch) = routing::voice(&line.voice);
        let speed = pace * line.speed;
        let audio = match &line.content {
            Content::Text(text)|Content::Preview(text,_)=>render_line(&external,text,&line.voice,speed,&cancelled,||{
                if !local{return Err(crate::phrases::L::get("ui.lang.voice_not_downloaded"))}
                let current=voice.lock().unwrap().clone();
                let selected=match &line.content{
                    Content::Preview(_,lang) if *lang!=current.language =>Arc::new(Voice::new(&current.root,lang)),
                    _=>current,
                };
                selected.render(text,&line.voice,speed,Some(cancelled.clone()))
            }),
            Content::Audio(wav)=>Ok(wav.as_ref().clone()),
            Content::Recording(path, _) => std::fs::read(path).map_err(|e| e.to_string()),
        };
        let result = if cancelled.load(Ordering::Acquire) {
            Ok(())
        } else {
            // The driver's own recordings and the recorded language packs are played verbatim.
            let pitch = if matches!(line.content, Content::Recording(..)) {1.} else {pitch};
            audio.and_then(|wav| playback.play(&wav, pitch, &cancelled, &mut || {
                history.lock().unwrap().started(&line, Instant::now());
            }))
        };
        let mut q = queue.0.lock().unwrap();
        let current = q.current.take().unwrap();
        if current.resume && !q.closing {
            q.insert(current.line, true);
        }
        if let Err(message) = result {
            q.last_error = Some(message);
        }
        q.ended = Some(Instant::now());
        queue.1.notify_all();
    }
}

impl CoachSpeech for Speech {
    fn voice_key(&self, coach: &str) -> String {
        let external = self.external.lock().unwrap().as_ref().and_then(|v|v.key(coach));
        let key = external.unwrap_or_else(||self.voice.lock().unwrap().key(coach).to_owned());
        let (speed, pitch) = routing::voice(coach);
        format!("{key}@{speed:.2}@{pitch:.2}")
    }
    fn language(&self) -> String {
        self.voice.lock().unwrap().language.clone()
    }
    fn volume(&self) -> f32 {
        routing::gain(routing::Level::Coach)
    }
    fn device_number(&self) -> i32 {
        -1
    }
    fn tones_available(&self) -> bool {
        !self.muted.load(Ordering::Acquire)
    }
    fn speech_available(&self) -> bool {
        self.tones_available() && self.voice_available.load(Ordering::Acquire)
    }
    fn watch_cue(&self, coach: &str, text: &str) -> Option<Arc<crate::phrases::corner_coach_voice::CueStart>> {
        // A note is optional. Never hold up telemetry while reading out a note.
        self.history.try_lock().ok()?.watch_cue(coach, text)
    }
    fn running(&self) -> bool {
        !self.queue.0.lock().unwrap().closing
    }
    fn is_busy(&self) -> bool {
        let q = self.queue.0.lock().unwrap();
        q.current.is_some() || !q.lines.is_empty()
    }
    fn render_wav(&self, text: &str, coach: &str) -> Option<Vec<u8>> {
        if !self.speech_available() {
            return None;
        }
        let voice = self.voice.lock().unwrap().clone();
        let (speed, _) = routing::voice(coach);
        match render_line(&self.external,text,coach,speed,&AtomicBool::new(false),||if self.local{voice.render(text,coach,speed,None)}else{Err(crate::phrases::L::get("ui.lang.manager_not_started"))}) {
            Ok(wav) => Some(wav),
            Err(e) => {
                self.queue.0.lock().unwrap().last_error = Some(e);
                None
            }
        }
    }
    fn interrupt_current(&self) {
        self.queue.0.lock().unwrap().cancel(true);
    }
    fn hold_for(&self, seconds: f64) {
        let Some(until) = Duration::try_from_secs_f64(seconds)
            .ok()
            .and_then(|d| Instant::now().checked_add(d))
        else {
            return;
        };
        let mut q = self.queue.0.lock().unwrap();
        q.hold_until = Some(q.hold_until.unwrap_or(until).max(until));
        self.queue.1.notify_one();
    }
    fn speak(&self, text: &str, coach: &str, interrupt: bool) {
        if text.trim().is_empty() {
            return;
        }
        if interrupt {
            self.stop();
        }
        self.add(text, coach, Priority::Ordinary, None, "", false);
    }
    fn speak_queued(&self, text: &str, coach: &str, max_wait: Option<f64>) {
        self.add(text, coach, Priority::Ordinary, max_wait, "", false);
    }
    fn set_queue_held(&self, held: bool) {
        self.queue.0.lock().unwrap().held = held;
        self.queue.1.notify_one();
    }
}

impl TtsService for Speech {
    fn seconds_since_speech_ended(&self) -> f64 {
        self.queue
            .0
            .lock()
            .unwrap()
            .ended
            .map_or(9999.0, |t| t.elapsed().as_secs_f64())
    }
    fn speak_line(&self, text: &str, voice: &str, max_wait: Option<f64>, trigger: &str) {
        self.add(text, voice, Priority::Ordinary, max_wait, trigger, false);
    }
    fn speak_pre_recorded(&self, path: &Path, voice: &str) {
        self.speak_pack_line(path, voice, "");
    }

    fn speak_pack_line(&self, path: &Path, voice: &str, text: &str) {
        if !path.is_file() {
            return;
        }
        let line = Line {
            voice: voice.into(),
            content: Content::Recording(path.into(), text.into()),
            priority: Priority::Ordinary,
            queued: Instant::now(),
            max_wait: Duration::from_secs(if voice == "Fred" { 12 } else { 25 }),
            speed: 1.0,
        };
        let mut q=self.queue.0.lock().unwrap();
        if q.muted {return}
        q.insert(line, false);
        self.queue.1.notify_one();
    }
    fn speak_reply(&self, text: &str, voice: &str) {
        self.add(text, voice, Priority::Reply, None, "", false);
    }
    fn speak_urgent(&self, text: &str, voice: &str, max_wait: Option<f64>) {
        self.add(text, voice, Priority::Urgent, max_wait, "", false);
    }
    fn speak_spotter(&self, text: &str, voice: &str, replace: bool, max_wait: Option<f64>) {
        self.add(text, voice, Priority::Spotter, max_wait, "", replace);
    }
    fn cut_voice(&self, voice: &str) {
        let mut q = self.queue.0.lock().unwrap();
        q.lines.retain(|l| l.voice != voice);
        if voice == "Fred"
            && q.current
                .as_ref()
                .is_some_and(|c| c.line.voice == voice && c.line.priority < Priority::Urgent)
        {
            q.cancel(false);
        }
    }
    fn stop(&self) {
        let mut q = self.queue.0.lock().unwrap();
        q.lines.clear();
        q.cancel(false);
        self.queue.1.notify_one();
    }
    fn spotter_hold(&self) -> bool {
        self.queue.0.lock().unwrap().spotter_hold.is_some()
    }
    fn set_spotter_hold(&self, hold: bool) {
        let now = Instant::now();
        let mut q = self.queue.0.lock().unwrap();
        if hold && q.spotter_hold.is_none() {
            q.spotter_hold = Some(now);
            if q.current
                .as_ref()
                .is_some_and(|c| c.line.priority != Priority::Spotter)
            {
                q.cancel(true);
            }
        } else if !hold {
            if let Some(start) = q.spotter_hold.take() {
                for line in q
                    .lines
                    .iter_mut()
                    .filter(|l| l.priority == Priority::Urgent)
                {
                    line.queued += now - start.max(line.queued);
                }
            }
        }
        self.queue.1.notify_one();
    }
    fn uses_pack_audio(&self, coach: &str) -> bool {
        if self.external.lock().unwrap().as_ref().and_then(|p|p.key(coach)).is_some(){return false;}
        !self
            .voice
            .lock()
            .unwrap()
            .key(coach)
            .starts_with("supertonic:")
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::mpsc;

    fn line(voice: &str, priority: Priority, queued: Instant) -> Line {
        Line {
            voice: voice.into(),
            content: Content::Text("sample".into()),
            priority,
            queued,
            max_wait: Duration::from_secs(2),
            speed: 1.0,
        }
    }

    #[test]
    fn countdown_holds_normal_lines_and_stale_calls_expire() {
        let start = Instant::now();
        let mut q = Queue {
            held: true,
            ..Default::default()
        };
        q.insert(line("Fred", Priority::Ordinary, start), false);
        q.insert(line("Carlo", Priority::Reply, start), false);
        q.insert(line("Jack", Priority::Urgent, start), false);
        q.spotter_hold = Some(start);
        assert!(q.next(start).is_none());
        q.insert(line("Jack", Priority::Spotter, start), false);
        assert_eq!(q.next(start).unwrap().voice, "Jack");
        q.spotter_hold = None;
        assert!(matches!(q.next(start).unwrap().priority, Priority::Urgent));
        assert!(q.next(start).is_none());
        q.held = false;
        assert!(matches!(q.next(start).unwrap().priority, Priority::Reply));
        assert!(q.next(start + Duration::from_secs(3)).is_none());
    }

    struct FakeOutput(mpsc::SyncSender<&'static str>);

    impl Playback for FakeOutput {
        fn play(&self, wav: &[u8], pitch: f32, cancelled: &AtomicBool, _started: &mut dyn FnMut()) -> Result<(), String> {
            assert_eq!(pitch, 1.);
            assert_eq!(wav, b"recorded");
            self.0.send("playing").unwrap();
            let start = Instant::now();
            while !cancelled.load(Ordering::Acquire) && start.elapsed() < Duration::from_secs(2) {
                std::thread::sleep(Duration::from_millis(5));
            }
            if !cancelled.load(Ordering::Acquire) {
                return Err("Missing cancellation".into());
            }
            self.0.send("stopped").unwrap();
            Ok(())
        }
    }

    #[test]
    fn preview_plays_the_exact_recording_without_changing_the_current_language() {
        let dir=tempfile::tempdir().unwrap();
        let file=dir.path().join("test.wav");
        std::fs::write(&file,b"recorded").unwrap();
        let (out,events)=mpsc::sync_channel(2);
        let speech=Speech::start(dir.path(),"en",Box::new(FakeOutput(out))).unwrap();
        speech.preview("Ga nu","Jack","nl",Some(&file));
        assert_eq!(events.recv_timeout(Duration::from_secs(2)).unwrap(),"playing");
        assert_eq!(speech.language(),"en");
        speech.set_muted(true);
        assert_eq!(events.recv_timeout(Duration::from_secs(2)).unwrap(),"stopped");
        speech.preview("Ga nu","Jack","nl",Some(&file));
        assert!(speech.queue.0.lock().unwrap().lines.is_empty());
    }

    #[test]
    fn stop_interrupts_playback_and_discards_waiting_lines() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("recording.wav");
        std::fs::write(&file, b"recorded").unwrap();
        let (tx, rx) = mpsc::sync_channel(2);
        let speech = Speech::start(dir.path(), "nl", Box::new(FakeOutput(tx))).unwrap();
        speech.speak_pre_recorded(&file, "Fred");
        assert_eq!(rx.recv_timeout(Duration::from_secs(2)).unwrap(), "playing");
        speech.speak_pre_recorded(&file, "Jack");
        speech.stop();
        assert_eq!(rx.recv_timeout(Duration::from_secs(2)).unwrap(), "stopped");
        drop(speech);
        assert!(rx.try_recv().is_err());
    }

    #[test]
    fn muting_stops_the_current_sound_until_the_user_enables_voices_again() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("recording.wav");
        std::fs::write(&file, b"recorded").unwrap();
        let (tx, rx) = mpsc::sync_channel(2);
        let speech = Speech::start(dir.path(), "nl", Box::new(FakeOutput(tx))).unwrap();
        speech.speak_pre_recorded(&file, "Jack");
        assert_eq!(rx.recv_timeout(Duration::from_secs(2)).unwrap(), "playing");
        speech.speak_pre_recorded(&file, "Fred");
        speech.set_muted(true);
        assert_eq!(rx.recv_timeout(Duration::from_secs(2)).unwrap(), "stopped");
        speech.speak_pre_recorded(&file, "Carlo");
        speech.speak_urgent("test", "Jack", None);
        assert!(!speech.speech_available());
        assert!(speech.render_wav("test", "Carlo").is_none());
        assert!(speech.queue.0.lock().unwrap().lines.is_empty());
        speech.set_muted(false);
        speech.speak_pre_recorded(&file, "Jack");
        assert_eq!(rx.recv_timeout(Duration::from_secs(2)).unwrap(), "playing");
        speech.stop();
    }

    #[test]
    #[ignore="requires installed PitCrew Voices"]
    fn failed_provider_renders_a_real_local_coach_without_opening_a_speaker(){
        struct Unavailable(std::sync::atomic::AtomicBool);
        impl ExternalVoice for Unavailable{
            fn key(&self,_:&str)->Option<String>{Some("failed-test".into())}
            fn render(&self,_:&str,_:&str,_:f32,_:&AtomicBool)->Result<Vec<u8>,String>{self.0.store(true,Ordering::Release);Err("fixture offline".into())}
        }
        let root=std::env::var_os("PITCREW_TEST_VOICES").map(PathBuf::from).or_else(find_voices).unwrap();
        let cloud=Arc::new(Unavailable(AtomicBool::new(false)));
        let s=Speech::open(&root,"nl").unwrap();s.set_external(Some(cloud.clone()));
        let wave=s.render_wav("De banden zijn op temperatuur.","Jack").unwrap();
        let mut reader=hound::WavReader::new(std::io::Cursor::new(wave)).unwrap();
        assert!(cloud.0.load(Ordering::Acquire));assert!(reader.samples::<i16>().any(|v|v.unwrap().unsigned_abs()>200));
    }

    #[test]
    #[ignore = "requires installed PitCrew Voices"]
    fn installed_coaches_render_audible_offline_audio() {
        let root = std::env::var_os("PITCREW_TEST_VOICES")
            .map(PathBuf::from)
            .or_else(find_voices)
            .unwrap();
        let speech = Speech::open(&root, "nl").unwrap();
        for coach in ["Jack", "Carlo", "Fred"] {
            let wav = speech
                .render_wav("De banden zijn op temperatuur.", coach)
                .expect("audio");
            let mut reader = hound::WavReader::new(std::io::Cursor::new(wav)).unwrap();
            assert!(reader.duration() > reader.spec().sample_rate / 2);
            assert!(reader
                .samples::<i16>()
                .any(|v| v.unwrap().unsigned_abs() > 200));
        }
    }
}
