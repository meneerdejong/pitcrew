use super::dataset::{atomic, language, Project};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::{
    ffi::{OsStr, OsString},
    fs,
    io::{self, BufRead, BufReader, Read, Write},
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    time::Duration,
};

const CHECKPOINT:&str="https://huggingface.co/datasets/rhasspy/piper-checkpoints/resolve/main/en/en_US/ljspeech/medium/lj-med_1000.ckpt";
const MODEL_HASH: &str = "dcf2449bdbdaad09256a08dfac211c59f6b36ce8d3f244fd844a9eb1d7384c7c";
const MODEL_LEN: u64 = 845_889_993;
const KIT: &[u8] = include_bytes!("../../../../../PitCrew.Services/Resources/VoiceLab/voicelab.py");
const ALIGN: &[u8] =
    include_bytes!("../../../../../PitCrew.Services/Resources/VoiceLab/monotonic_align_core.py");
fn fail(msg: &str) -> io::Error {
    io::Error::other(msg.to_string())
}
fn python(root: &Path) -> PathBuf {
    root.join(if cfg!(windows) {
        "env/Scripts/python.exe"
    } else {
        "env/bin/python"
    })
}
pub fn ready(root: &Path) -> bool {
    python(root).is_file()
        && root.join("base/ljspeech-medium.ckpt").is_file()
        && fs::read_to_string(root.join("setup.version")).is_ok_and(|s| s.trim() == "1")
}
pub fn checkpoint(project: &Path) -> bool {
    let work = project.join("work");
    if ["pause.ckpt", "checkpoints/latest.ckpt"]
        .iter()
        .any(|f| work.join(f).is_file())
    {
        return true;
    }
    fs::read_dir(work.join("lightning_logs"))
        .into_iter()
        .flatten()
        .filter_map(Result::ok)
        .any(|p| p.path().join("checkpoints/last.ckpt").is_file())
}
pub fn voice_id(lang: &str, name: &str) -> String {
    use unicode_normalization::UnicodeNormalization;
    let slug: String = name
        .to_lowercase()
        .nfd()
        .filter(char::is_ascii_alphanumeric)
        .take(24)
        .collect();
    format!(
        "{}-pitcrew_{}-medium",
        language(lang).2,
        if slug.is_empty() { "voice" } else { &slug }
    )
}
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Action {
    Setup,
    Train,
    Sample,
    Export,
}
#[derive(Clone)]
pub struct Job {
    pub action: Action,
    pub stop: Arc<AtomicBool>,
    pub status: Arc<Mutex<Value>>,
}
impl Job {
    pub fn new(action: Action) -> Self {
        Self {
            action,
            stop: Arc::default(),
            status: Arc::new(Mutex::new(Value::Null)),
        }
    }
    fn report(&self, mut event: Value) {
        let mut previous = self.status.lock().unwrap();
        if self.action == Action::Train && event.is_object() {
            if event["event"] == "milestone" {
                event["milestone"] = event["step"].clone();
            }
            for field in ["lines", "minutes", "milestone", "step", "total", "eta_s"] {
                if event[field].is_null() && !previous[field].is_null() {
                    event[field] = previous[field].clone();
                }
            }
        }
        *previous = event;
    }
    fn check(&self) -> io::Result<()> {
        if self.stop.load(Ordering::Acquire) {
            Err(fail("cancelled"))
        } else {
            Ok(())
        }
    }
}
fn command(program: impl AsRef<OsStr>) -> Command {
    let mut cmd = Command::new(program);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x08000000);
    }
    cmd.stdin(Stdio::null());
    cmd
}
fn kit(root: &Path) -> io::Result<()> {
    atomic(&root.join("kit/voicelab.py"), KIT)?;
    atomic(&root.join("kit/monotonic_align_core.py"), ALIGN)
}
fn cached(path: &Path, len: u64, hash: &str) -> bool {
    (|| -> io::Result<bool> {
        let mut f = fs::File::open(path)?;
        if f.metadata()?.len() != len {
            return Ok(false);
        }
        let mut h = Sha256::new();
        io::copy(&mut f, &mut h)?;
        Ok(format!("{:x}", h.finalize()) == hash)
    })()
    .unwrap_or(false)
}
fn download(url: &str, path: &Path, len: u64, hash: &str, job: &Job) -> io::Result<()> {
    if cached(path, len, hash) {
        return Ok(());
    }
    let parent = path.parent().unwrap();
    fs::create_dir_all(parent)?;
    let http = ureq::AgentBuilder::new()
        .timeout_connect(Duration::from_secs(12))
        .timeout_read(Duration::from_secs(45))
        .build();
    let mut input = http
        .get(url)
        .call()
        .map_err(|_| fail("download"))?
        .into_reader();
    let mut f = tempfile::NamedTempFile::new_in(parent)?;
    let mut h = Sha256::new();
    let mut size = 0;
    let mut buf = [0; 65536];
    loop {
        job.check()?;
        let n = input.read(&mut buf)?;
        if n == 0 {
            break;
        }
        size += n as u64;
        if size > len {
            return Err(fail("size"));
        }
        h.update(&buf[..n]);
        f.write_all(&buf[..n])?;
        job.report(serde_json::json!({"event":"download","percent":100*size/len}));
    }
    if size != len || format!("{:x}", h.finalize()) != hash {
        return Err(fail("checksum"));
    }
    f.as_file().sync_all()?;
    f.persist(path).map_err(|e| e.error)?;
    Ok(())
}
fn run(mut cmd: Command, job: &Job, stop_file: Option<&Path>) -> io::Result<Value> {
    job.check()?;
    // Only the helper's bounded JSON status is retained. uv/pip and Python diagnostics are never captured without limit.
    let mut child = cmd.stdout(Stdio::piped()).stderr(Stdio::null()).spawn()?;
    let stdout = child.stdout.take().unwrap();
    let view = job.clone();
    let output = std::thread::spawn(move || {
        let mut last = Value::Null;
        for line in BufReader::new(stdout).lines().map_while(Result::ok) {
            if line.len() <= 16384 {
                if let Ok(v) = serde_json::from_str::<Value>(&line) {
                    if v["event"].is_string() {
                        view.report(v.clone());
                        last = v;
                    }
                }
            }
        }
        last
    });
    let started = std::time::Instant::now();
    loop {
        if let Some(status) = child.try_wait()? {
            let last = output.join().unwrap_or_default();
            if !status.success() {
                return Err(fail(last["reason"].as_str().unwrap_or("process failed")));
            }
            return Ok(last);
        }
        if job.stop.load(Ordering::Acquire) {
            if let Some(path) = stop_file {
                let _ = fs::write(path, []);
            } else {
                let _ = child.kill();
            }
        }
        if started.elapsed()
            > Duration::from_secs(if stop_file.is_some() {
                12 * 3600
            } else {
                2 * 3600
            })
        {
            let _ = child.kill();
        }
        std::thread::sleep(Duration::from_millis(150));
    }
}

/// Only short native queries run here. In particular a stalled NVIDIA driver
/// must not leave the setup check running indefinitely.
fn query(cmd: &mut Command) -> Option<String> {
    let mut child = cmd
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .ok()?;
    for _ in 0..100 {
        match child.try_wait() {
            Ok(Some(status)) => {
                if !status.success() {
                    return None;
                }
                let mut out = String::new();
                child
                    .stdout
                    .take()?
                    .take(16 * 1024)
                    .read_to_string(&mut out)
                    .ok()?;
                return Some(out);
            }
            Ok(None) => std::thread::sleep(Duration::from_millis(100)),
            Err(_) => break,
        }
    }
    let _ = child.kill();
    let _ = child.wait();
    None
}

struct Gpu {
    name: String,
    memory_mib: u32,
}
impl Gpu {
    fn parse(output: &str) -> Option<Self> {
        let line = output.lines().find(|line| !line.trim().is_empty())?;
        let (name, memory) = line.rsplit_once(',')?;
        let name = name.trim().trim_matches('"');
        if name.is_empty() {
            return None;
        }
        Some(Self {
            name: name.to_owned(),
            memory_mib: memory.trim().parse().ok()?,
        })
    }
    fn detect() -> Option<Self> {
        let output = query(command("nvidia-smi").args([
            "--query-gpu=name,memory.total",
            "--format=csv,noheader,nounits",
        ]))?;
        Self::parse(&output)
    }
    fn can_train(&self) -> bool {
        self.memory_mib >= 5632
    }
    fn description(&self) -> String {
        let gb = f64::from(self.memory_mib) / 1024.;
        let value = format!("{gb:.1}");
        super::fmt(
            if self.can_train() {
                "check_gpu_ok"
            } else {
                "check_gpu_small"
            },
            &[self.name.clone(), value.trim_end_matches(".0").to_owned()],
        )
    }
}

#[cfg(target_os = "linux")]
fn free_bytes(folder: &Path) -> Option<u64> {
    let out = query(
        command("df")
            .args(["-B1", "--output=avail", "--"])
            .arg(folder),
    )?;
    out.lines().last()?.trim().parse().ok()
}
#[cfg(windows)]
fn free_bytes(folder: &Path) -> Option<u64> {
    use std::os::windows::ffi::OsStrExt;
    #[link(name = "kernel32")]
    extern "system" {
        fn GetDiskFreeSpaceExW(
            directory: *const u16,
            available: *mut u64,
            total: *mut u64,
            free: *mut u64,
        ) -> i32;
    }
    let path: Vec<_> = folder.as_os_str().encode_wide().chain([0]).collect();
    let mut available = 0_u64;
    // The UTF-16 path and the returned number live through the synchronous
    // call. Both unused outputs are optional.
    let ok = unsafe {
        GetDiskFreeSpaceExW(
            path.as_ptr(),
            &mut available,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    };
    (ok != 0).then_some(available)
}
#[cfg(not(any(windows, target_os = "linux")))]
fn free_bytes(_: &Path) -> Option<u64> {
    None
}

const GIB: u64 = 1024 * 1024 * 1024;
#[derive(Default)]
pub(super) struct PcCheck {
    gpu: Option<Gpu>,
    available: Option<u64>,
    pending: Option<std::thread::JoinHandle<(Option<Gpu>, Option<u64>)>>,
    folder: Option<PathBuf>,
}
impl PcCheck {
    pub fn refresh(&mut self) {
        self.folder = None;
    }
    pub fn show(&mut self, ui: &mut eframe::egui::Ui, folder: &Path, installed: bool) -> bool {
        if self.pending.as_ref().is_some_and(|job| job.is_finished()) {
            let (gpu, available) = self.pending.take().unwrap().join().unwrap_or_default();
            self.gpu = gpu;
            self.available = available;
        }
        if self.pending.is_none() && self.folder.as_deref() != Some(folder) {
            let path = folder.to_owned();
            self.folder = Some(path.clone());
            self.pending = Some(std::thread::spawn(move || {
                (Gpu::detect(), free_bytes(&path))
            }));
        }
        if self.pending.is_some() {
            ui.weak(super::t("check_gpu_looking"));
            ui.ctx().request_repaint_after(Duration::from_millis(100));
            return false;
        }
        let suitable = self.gpu.as_ref().is_some_and(Gpu::can_train);
        let status = |ok| if ok { "✓" } else { "✗" };
        let gpu = self
            .gpu
            .as_ref()
            .map(Gpu::description)
            .unwrap_or_else(|| super::t("check_gpu_none"));
        ui.label(format!("{} {gpu}", status(suitable)));
        if let Some(bytes) = self.available {
            let disk = super::fmt("check_disk", &[format!("{:.0}", bytes as f64 / GIB as f64)]);
            ui.label(format!("{} {disk}", status(installed || bytes >= 9 * GIB)));
        }
        suitable
    }
}

fn setup(root: &Path, job: &Job) -> io::Result<()> {
    let gpu = Gpu::detect().ok_or_else(|| fail(&super::t("check_gpu_none")))?;
    if !gpu.can_train() {
        return Err(fail(&gpu.description()));
    }
    let (release, bytes, hash) = if cfg!(windows) {
        (
            "uv-x86_64-pc-windows-msvc.zip",
            15308685,
            "3b2661a463a5baea7f5076ea2b25ab71d77f36a6c0d809e5350651792f80a672",
        )
    } else {
        (
            "uv-x86_64-unknown-linux-gnu.tar.gz",
            16738706,
            "eadd9d27c134ab5ac1ffd4473b97a741407f3ea238288f03121fc4deddf90220",
        )
    };
    let uv = root.join(if cfg!(windows) {
        "bin/uv.exe"
    } else {
        "bin/uv"
    });
    let archive = root.join("cache").join(release);
    download(
        &format!("https://github.com/astral-sh/uv/releases/download/0.13.1/{release}"),
        &archive,
        bytes,
        hash,
        job,
    )?;
    let executable = if cfg!(windows) {
        let mut zip = zip::ZipArchive::new(fs::File::open(&archive)?).map_err(io::Error::other)?;
        let mut buf = Vec::new();
        zip.by_name("uv.exe")
            .map_err(io::Error::other)?
            .read_to_end(&mut buf)?;
        buf
    } else {
        let res = command("tar")
            .args(["-xzOf"])
            .arg(&archive)
            .arg("uv-x86_64-unknown-linux-gnu/uv")
            .output()?;
        if !res.status.success() {
            return Err(fail("tar"));
        }
        res.stdout
    };
    atomic(&uv, &executable)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(&uv, fs::Permissions::from_mode(0o700))?;
    }
    let uv_command = || {
        let mut cmd = command(&uv);
        cmd.env("UV_CACHE_DIR", root.join("cache"))
            .env("UV_PYTHON_INSTALL_DIR", root.join("python"))
            .env("UV_NO_PROGRESS", "1");
        cmd
    };
    if !python(root).is_file() {
        let mut c = uv_command();
        c.arg("venv")
            .arg(root.join("env"))
            .args(["--python", "3.11"]);
        run(c, job, None)?;
    }
    for deps in [
        &[
            "torch==2.8.0",
            "--index-url",
            "https://download.pytorch.org/whl/cu128",
        ][..],
        &["piper-tts[train]==1.8.0", "numba", "soundfile"][..],
    ] {
        let mut c = uv_command();
        c.args(["pip", "install", "--python"])
            .arg(python(root))
            .args(deps);
        run(c, job, None)?;
    }
    download(
        CHECKPOINT,
        &root.join("base/ljspeech-medium.ckpt"),
        MODEL_LEN,
        MODEL_HASH,
        job,
    )?;
    kit(root)?;
    let mut c = command(python(root));
    c.arg(root.join("kit/voicelab.py")).arg("check");
    let status = run(c, job, None)?;
    if status["cuda"] != true || status["vram_gb"].as_f64().unwrap_or(0.) < 5.5 {
        return Err(fail("CUDA / VRAM"));
    }
    atomic(&root.join("setup.version"), b"1")
}

pub struct Inputs {
    pub root: PathBuf,
    pub project: PathBuf,
    pub lang: String,
    pub name: String,
    pub output: PathBuf,
    pub text: String,
}
impl Inputs {
    pub fn from(p: &Project, root: PathBuf, text: String) -> Self {
        Self {
            output: p
                .dir
                .join("export")
                .join(format!("{}.onnx", voice_id(&p.lang, &p.name))),
            project: p.dir.clone(),
            name: p.name.clone(),
            lang: p.lang.clone(),
            root,
            text,
        }
    }
    pub fn run(&self, job: &Job) -> io::Result<Option<PathBuf>> {
        if job.action == Action::Setup {
            setup(&self.root, job)?;
            return Ok(None);
        }
        kit(&self.root)?;
        let work = self.project.join("work");
        fs::create_dir_all(&work)?;
        let call = |action: &str, args: Vec<OsString>, stopping: bool| -> io::Result<Value> {
            let mut c = command(python(&self.root));
            c.arg(self.root.join("kit/voicelab.py"))
                .arg(action)
                .arg("--work")
                .arg(&work)
                .args(args);
            let stop = work.join("stop");
            run(c, job, stopping.then_some(stop.as_path()))
        };
        match job.action {
            Action::Train => {
                let base = self.root.join("base/ljspeech-medium.ckpt");
                if !cached(&base, MODEL_LEN, MODEL_HASH) {
                    return Err(fail("checkpoint checksum"));
                }
                let prepared = call(
                    "prepare",
                    vec![
                        "--recordings".into(),
                        self.project.join("takes").into_os_string(),
                        "--list".into(),
                        self.project.join("lines.csv").into_os_string(),
                    ],
                    false,
                )?;
                if prepared["lines"].as_u64().unwrap_or(0) < 300 {
                    return Err(fail("300"));
                }
                call(
                    "train",
                    vec![
                        "--base".into(),
                        base.into_os_string(),
                        "--espeak".into(),
                        language(&self.lang).1.into(),
                        "--steps".into(),
                        "10000".into(),
                    ],
                    true,
                )?;
                Ok(None)
            }
            Action::Sample => {
                let out = self.project.join("sample.wav");
                call(
                    "sample",
                    vec![
                        "--text".into(),
                        self.text.clone().into(),
                        "--out".into(),
                        out.clone().into_os_string(),
                    ],
                    false,
                )?;
                Ok(Some(out))
            }
            Action::Export => {
                fs::create_dir_all(self.output.parent().unwrap())?;
                call(
                    "export",
                    vec![
                        "--out".into(),
                        self.output.clone().into_os_string(),
                        "--name".into(),
                        self.name.clone().into(),
                    ],
                    false,
                )?;
                Ok(Some(self.output.clone()))
            }
            Action::Setup => unreachable!(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn start_check_matches_the_first_gpu_and_setup_threshold() {
        for value in ["", "NVIDIA, N/A", "missing comma", ", 8192"] {
            assert!(Gpu::parse(value).is_none());
        }
        let small = Gpu::parse("  NVIDIA GTX, 4096\r\nNVIDIA RTX, 8192").unwrap();
        assert_eq!(small.name, "NVIDIA GTX");
        assert!(!small.can_train());
        assert!(!Gpu::parse("GPU, 5631").unwrap().can_train());
        assert!(Gpu::parse("GPU, 5632").unwrap().can_train());
        assert!(Gpu::parse("NVIDIA RTX, 8192").unwrap().can_train());
    }
    #[test]
    fn available_space_uses_the_project_volume_even_with_spaces() {
        let d = tempfile::tempdir().unwrap();
        let folder = d.path().join("lab project");
        fs::create_dir(&folder).unwrap();
        assert!(free_bytes(&folder).is_some());
    }
    #[test]
    fn original_kit_and_checkpoints_are_resumable_without_cuda() {
        let d = tempfile::tempdir().unwrap();
        kit(d.path()).unwrap();
        assert_eq!(fs::read(d.path().join("kit/voicelab.py")).unwrap(), KIT);
        assert!(!ready(d.path()));
        assert!(!checkpoint(d.path()));
        atomic(&d.path().join("work/checkpoints/latest.ckpt"), b"fixture").unwrap();
        assert!(checkpoint(d.path()));
        assert_eq!(voice_id("nl", "André!"), "nl_NL-pitcrew_andre-medium");
    }

    #[test]
    fn step_retains_prepared_dataset_and_milestone() {
        let job = Job::new(Action::Train);
        job.report(serde_json::json!({"event":"prepared","lines":312,"minutes":7.8}));
        job.report(serde_json::json!({"event":"milestone","step":500,"total":10000}));
        job.report(serde_json::json!({"event":"step","step":510,"total":10000,"eta_s":6120}));
        let status = job.status.lock().unwrap();
        assert_eq!(status["lines"], 312);
        assert_eq!(status["milestone"], 500);
        assert_eq!(status["step"], 510);
        assert_eq!(status["eta_s"], 6120);
    }

    #[cfg(unix)]
    #[test]
    fn runner_reports_bounded_status_and_requests_a_cooperative_pause() {
        let d = tempfile::tempdir().unwrap();
        let stop = d.path().join("stop");
        let mut cmd = command("python3");
        cmd.args([
            "-c",
            r#"import sys,time,json,pathlib
p=pathlib.Path(sys.argv[1])
print(json.dumps({'event':'training','step':1,'total':10}),flush=True)
for i in range(500):
 if p.exists():break
 time.sleep(.01)
print(json.dumps({'event':'paused' if p.exists() else 'timeout'}),flush=True)"#,
        ])
        .arg(&stop);
        let job = Job::new(Action::Train);
        let handle = job.clone();
        let join = std::thread::spawn(move || run(cmd, &handle, Some(&stop)));
        for _ in 0..100 {
            if job.status.lock().unwrap()["event"] == "training" {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(job.status.lock().unwrap()["event"], "training");
        job.stop.store(true, Ordering::Release);
        assert_eq!(join.join().unwrap().unwrap()["event"], "paused");
    }
}
